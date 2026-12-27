using Reeve.Adapters.Zha.Contracts;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Actions;
using Reeve.PluginAbstractions.Configuration;

namespace Reeve.Plugins.Zha;

internal sealed class RemoveDeviceFlow(ZhaPlugin plugin) : IInstanceActionFlow
{
    internal const string StepChoose = "remove-choose";
    internal const string FieldDevice = "Device";
    internal const string FieldForce = "Force";

    public string ActionId => "remove-device";

    public string Label => "Remove a Zigbee device";

    public ConfigFlowStep StartStep => plugin.KnownDevices is { Count: > 0 } devices
        ? ConfigFlowStep.Form(StepChoose, "Remove a Zigbee device",
        [
            new PluginConfigField(FieldDevice, "Device", PluginConfigFieldType.Select, Required: true, Sensitive: false, DefaultValue: null, Description: null)
            {
                Options = [.. devices.Select(device => new PluginConfigFieldOption(device.Ieee, $"{device.Name} ({device.Ieee})"))],
            },
            new PluginConfigField(FieldForce, "Remove it even if it does not answer", PluginConfigFieldType.Boolean, Required: false, Sensitive: false,
                DefaultValue: "false",
                Description: "For a device that is broken or gone. A device that still works keeps the network's key until you reset it."),
        ], "The device is told to leave the Zigbee network and is removed from Reeve. Wake a battery device just before you continue.")
        : ConfigFlowStep.InfoMessage(StepChoose, "Remove a Zigbee device", "The Zigbee network has no devices.");

    public async Task<ConfigFlowResult> SubmitAsync(
        string stepId, IReadOnlyDictionary<string, object?> answers, InstanceActionContext context, CancellationToken cancellationToken)
    {
        if (Answers.Text(answers, FieldDevice) is not { Length: > 0 } ieee) return new ConfigFlowResult.Retry("Choose a device.");
        var force = Answers.IsTrue(answers, FieldForce);
        var reply = await plugin.ControlAsync(new ZhaControl(ZhaControlActions.Remove, Ieee: ieee, Force: force), ZhaPlugin.CommandTimeout, cancellationToken);
        await context.HostServices.AuditSink.WriteAsync("plugin.zha.remove_device", "Plugin", actorUserId: context.UserId,
            metadata: new { ieee, force, success = reply.Success, reply.ErrorCode }, cancellationToken: cancellationToken);
        return reply switch
        {
            { Success: true } => new ConfigFlowResult.Finish(new Dictionary<string, object?>
            {
                ["Success"] = true,
                ["Description"] = $"Device {ieee} was removed from the Zigbee network.",
            }),
            { ErrorCode: ZhaErrorCodes.DeviceTimeout } =>
                new ConfigFlowResult.Retry("The device did not answer. Wake it and try again, or choose to remove it without its answer."),
            _ => new ConfigFlowResult.Error(reply.Message),
        };
    }

    public ValueTask OnFlowEndedAsync(string flowId, ConfigFlowEndReason reason, CancellationToken cancellationToken) => ValueTask.CompletedTask;
}
