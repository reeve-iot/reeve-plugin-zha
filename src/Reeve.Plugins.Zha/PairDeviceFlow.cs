using System.Globalization;
using System.Text.Json;
using Reeve.Adapters.Zha.Contracts;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Actions;
using Reeve.PluginAbstractions.Configuration;

namespace Reeve.Plugins.Zha;

internal sealed class PairDeviceFlow(ZhaPlugin plugin) : IInstanceActionFlow
{
    internal const string StepStart = "pair-start";
    internal const string StepWait = "pair-wait";
    internal const string FieldSeconds = "Seconds";
    internal const string FieldIeee = "Ieee";
    internal const string FieldInstallCode = "InstallCode";
    internal const int PollIntervalMs = 1000;

    private static readonly int[] InstallCodeLengths = [16, 20, 28, 36];

    public string ActionId => "pair-device";

    public string Label => "Add a Zigbee device";

    public ConfigFlowStep StartStep => ConfigFlowStep.Form(StepStart, "Add a Zigbee device",
    [
        new PluginConfigField(FieldSeconds, "Open the network for", PluginConfigFieldType.Select, Required: true, Sensitive: false,
            DefaultValue: "120", Description: "The network closes by itself after this time.")
        {
            Options =
            [
                new PluginConfigFieldOption("60", "1 minute"),
                new PluginConfigFieldOption("120", "2 minutes"),
                new PluginConfigFieldOption("240", "4 minutes"),
            ],
        },
        new PluginConfigField(FieldInstallCode, "Install code", PluginConfigFieldType.Password, Required: false, Sensitive: true, DefaultValue: null,
            Description: "Only for a device that is printed with an install code. Leave it empty otherwise."),
        new PluginConfigField(FieldIeee, "IEEE address", PluginConfigFieldType.Text, Required: false, Sensitive: false, DefaultValue: null,
            Description: "The 16-digit address printed next to the install code. Needed only with an install code."),
    ], "The coordinator opens the network when you continue. Then put the device into pairing mode as its manual describes.");

    public async Task<ConfigFlowResult> SubmitAsync(
        string stepId, IReadOnlyDictionary<string, object?> answers, InstanceActionContext context, CancellationToken cancellationToken) => stepId switch
    {
        StepStart => await BeginAsync(answers, context, cancellationToken),
        StepWait => await PollAsync(context.FlowId, cancellationToken),
        _ => new ConfigFlowResult.Error($"Unknown step '{stepId}'."),
    };

    public async ValueTask OnFlowEndedAsync(string flowId, ConfigFlowEndReason reason, CancellationToken cancellationToken) =>
        await plugin.ControlAsync(new ZhaControl(ZhaControlActions.StopPairing, flowId), ZhaPlugin.CommandTimeout, cancellationToken);

    private async Task<ConfigFlowResult> BeginAsync(
        IReadOnlyDictionary<string, object?> answers, InstanceActionContext context, CancellationToken cancellationToken)
    {
        if (!int.TryParse(Answers.Text(answers, FieldSeconds), CultureInfo.InvariantCulture, out var seconds) || seconds is < 1 or > 240)
        {
            return new ConfigFlowResult.Retry("Choose how long the network stays open.");
        }
        var code = Compact(Answers.Text(answers, FieldInstallCode));
        var ieee = Compact(Answers.Text(answers, FieldIeee));
        if ((code is null) != (ieee is null)) return new ConfigFlowResult.Retry("Enter the install code and the IEEE address together, or leave both empty.");
        if (ieee is not null && !IsHex(ieee, 16)) return new ConfigFlowResult.Retry("The IEEE address has 16 hexadecimal digits.");
        if (code is not null && !InstallCodeLengths.Any(length => IsHex(code, length)))
        {
            return new ConfigFlowResult.Retry("The install code has 16, 20, 28 or 36 hexadecimal digits, its checksum included.");
        }

        var reply = await plugin.ControlAsync(
            new ZhaControl(ZhaControlActions.StartPairing, context.FlowId, seconds, ieee, code), ZhaPlugin.CommandTimeout, cancellationToken);
        await context.HostServices.AuditSink.WriteAsync("plugin.zha.start_pairing", "Plugin", actorUserId: context.UserId,
            metadata: new { seconds, withInstallCode = code is not null, success = reply.Success, reply.ErrorCode }, cancellationToken: cancellationToken);
        return reply switch
        {
            { Success: true } => new ConfigFlowResult.NextStep(ConfigFlowStep.Polling(StepWait, "Waiting for the device", PollIntervalMs,
                "Put the device into pairing mode now. Keep a battery device awake by pressing its button until this step ends.")),
            { ErrorCode: ZhaErrorCodes.InvalidRequest } => new ConfigFlowResult.Retry(reply.Message),
            _ => new ConfigFlowResult.Error(reply.Message),
        };
    }

    private async Task<ConfigFlowResult> PollAsync(string flowId, CancellationToken cancellationToken)
    {
        var reply = await plugin.ControlAsync(new ZhaControl(ZhaControlActions.PairingStatus, flowId), ZhaPlugin.CommandTimeout, cancellationToken);
        if (reply is not { Success: true, PayloadJson: { } payload } || JsonSerializer.Deserialize(payload, ZhaPluginJson.Default.ZhaPairingStatus) is not { } status)
        {
            return new ConfigFlowResult.Error(reply.Message);
        }
        switch (status.Phase)
        {
            case ZhaPairingPhases.Waiting or ZhaPairingPhases.Interviewing:
                return new ConfigFlowResult.Poll(StepWait, PollIntervalMs);
            case ZhaPairingPhases.Paired:
                await plugin.ControlAsync(new ZhaControl(ZhaControlActions.StopPairing, flowId), ZhaPlugin.CommandTimeout, cancellationToken);
                return new ConfigFlowResult.Finish(new Dictionary<string, object?>
                {
                    ["Success"] = true,
                    ["Ieee"] = status.Ieee,
                    ["Description"] = $"{status.Name ?? "The device"} ({status.Ieee}) joined the network and appears as a device.",
                });
            default:
                return new ConfigFlowResult.Error(status.Message ?? "Pairing ended.");
        }
    }

    private static string? Compact(string? text)
    {
        var compact = text?.Replace(" ", "", StringComparison.Ordinal).Replace("-", "", StringComparison.Ordinal).Replace(":", "", StringComparison.Ordinal);
        if (compact?.StartsWith("0x", StringComparison.OrdinalIgnoreCase) == true) compact = compact[2..];
        return string.IsNullOrEmpty(compact) ? null : compact.ToLowerInvariant();
    }

    private static bool IsHex(string text, int length) => text.Length == length && text.All(char.IsAsciiHexDigit);
}

internal static class Answers
{
    public static string? Text(IReadOnlyDictionary<string, object?> answers, string field) =>
        answers.TryGetValue(field, out var value) ? value?.ToString()?.Trim() : null;

    public static bool IsTrue(IReadOnlyDictionary<string, object?> answers, string field) =>
        bool.TryParse(Text(answers, field), out var value) && value;
}
