using Reeve.PluginAbstractions;

namespace Reeve.Plugins.Zha;

public sealed class ZhaPluginRegistration : IPluginRegistration
{
    public IReadOnlyCollection<IPluginFactory> GetPluginFactories() => [new ZhaPluginFactory()];
}

public sealed class ZhaPluginFactory : IPluginFactory
{
    public string PluginTypeId => "zha";

    public string DisplayName => "Zigbee (ZHA)";

    public string Description => "Pair and control Zigbee devices from Reeve with a Zigbee coordinator on USB or in the network, without MQTT.";

    public PluginCategory Category => PluginCategory.Input;

    public IReadOnlyCollection<PluginConfigField> ConfigurationSchema =>
    [
        new PluginConfigField(ZhaPlugin.IdPrefixField, "Device id prefix", PluginConfigFieldType.Text, Required: true, Sensitive: false,
            DefaultValue: "default",
            Description: "Prefix of this network's device ids (<prefix>:<IEEE address>). Changing it gives every device a new id. It must not contain a colon."),
    ];

    public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host) =>
        new ZhaPlugin(instanceId, config, host);
}
