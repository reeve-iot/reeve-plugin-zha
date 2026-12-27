using Reeve.Adapters.Zha.Contracts;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Actions;
using Reeve.PluginAbstractions.Configuration;

namespace Reeve.Plugins.Zha;

internal sealed class NewNetworkFlow(ZhaPlugin plugin) : IInstanceActionFlow
{
    internal const string StepConfirm = "new-network-confirm";
    internal const string FieldConfirm = "Confirm";

    public string ActionId => "new-network";

    public string Label => "Start a new Zigbee network";

    public ConfigFlowStep StartStep => ConfigFlowStep.Form(StepConfirm, "Start a new Zigbee network",
    [
        new PluginConfigField(FieldConfirm, "Give up the former network and pair every device again", PluginConfigFieldType.Boolean, Required: true, Sensitive: false,
            DefaultValue: "false", Description: "The devices of the former network do not work until each of them has been reset and paired again."),
    ], "Use this when the coordinator has lost its network or was replaced. Enter a new network key in the parameters of the Zigbee adapter first. A coordinator that still holds a network is left as it is.");

    public async Task<ConfigFlowResult> SubmitAsync(
        string stepId, IReadOnlyDictionary<string, object?> answers, InstanceActionContext context, CancellationToken cancellationToken)
    {
        if (!Answers.IsTrue(answers, FieldConfirm)) return new ConfigFlowResult.Retry("Confirm that every device must be paired again.");
        var reply = await plugin.ControlAsync(new ZhaControl(ZhaControlActions.NewNetwork), ZhaPlugin.NewNetworkTimeout, cancellationToken);
        await context.HostServices.AuditSink.WriteAsync("plugin.zha.new_network", "Plugin", actorUserId: context.UserId,
            metadata: new { success = reply.Success, reply.ErrorCode }, cancellationToken: cancellationToken);
        return reply.Success
            ? new ConfigFlowResult.Finish(new Dictionary<string, object?>
            {
                ["Success"] = true,
                ["Description"] = "The new Zigbee network runs. Pair each device again.",
            })
            : new ConfigFlowResult.Error(reply.Message);
    }

    public ValueTask OnFlowEndedAsync(string flowId, ConfigFlowEndReason reason, CancellationToken cancellationToken) => ValueTask.CompletedTask;
}
