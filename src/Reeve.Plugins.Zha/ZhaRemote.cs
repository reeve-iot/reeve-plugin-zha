using Reeve.Adapters.Zha.Contracts;
using Reeve.Contracts;
using Reeve.PluginAbstractions;

namespace Reeve.Plugins.Zha;

internal static class ZhaRemote
{
    private const int ButtonsPerEndpoint = 4;
    private const int On = 0;
    private const int Off = 1;
    private const int Up = 2;
    private const int Down = 3;

    private static readonly string[] Clicks = [DeviceEventTypeTokens.ButtonSingleClick];
    private static readonly string[] Holds = [DeviceEventTypeTokens.ButtonSingleClick, DeviceEventTypeTokens.ButtonHold, DeviceEventTypeTokens.ButtonRelease];

    public static IReadOnlyList<DiscoveredSceneControllerChannel> ChannelsOf(ZhaDevice device)
    {
        var endpoints = ZhaDevices.RemoteEndpoints(device).ToList();
        var channels = new List<DiscoveredSceneControllerChannel>();
        foreach (var (position, endpoint) in endpoints.Index())
        {
            var suffix = endpoints.Count == 1 ? string.Empty : $" ({endpoint.Id})";
            void Add(int button, string name, string[] events) =>
                channels.Add(new DiscoveredSceneControllerChannel(position * ButtonsPerEndpoint + button, name + suffix, events));

            if (endpoint.Outputs.Contains(ZhaClusters.OnOff))
            {
                Add(On, "On or toggle", Clicks);
                Add(Off, "Off", Clicks);
            }
            if (endpoint.Outputs.Contains(ZhaClusters.Level))
            {
                Add(Up, "Brighter", Holds);
                Add(Down, "Darker", Holds);
            }
            if (!endpoint.Outputs.Contains(ZhaClusters.OnOff) && !endpoint.Outputs.Contains(ZhaClusters.Level))
            {
                Add(On, "Scenes", [DeviceEventTypeTokens.SceneControllerScene]);
            }
        }
        return channels;
    }

    public static (string Type, DeviceEventPayload Payload) EventOf(ZhaDevice device, ZhaRemoteEvent received, int? held)
    {
        var position = ZhaDevices.RemoteEndpoints(device).ToList().FindIndex(endpoint => endpoint.Id == received.Endpoint);
        var offset = Math.Max(0, position) * ButtonsPerEndpoint;
        (string, DeviceEventPayload) Click(int button) =>
            (DeviceEventTypeTokens.ButtonSingleClick, new DeviceEventPayload(ButtonIndex: offset + button, ClickCount: 1));

        return (received.Cluster, received.Command) switch
        {
            (ZhaClusters.OnOff, 0x01 or 0x02) => Click(On),
            (ZhaClusters.OnOff, 0x00 or 0x40) => Click(Off),
            (ZhaClusters.Level, 0x02 or 0x06) when Direction(received, "step_mode") is { } button => Click(button),
            (ZhaClusters.Level, 0x01 or 0x05) when Direction(received, "move_mode") is { } button =>
                (DeviceEventTypeTokens.ButtonHold, new DeviceEventPayload(ButtonIndex: offset + button)),
            (ZhaClusters.Level, 0x03 or 0x07) => (DeviceEventTypeTokens.ButtonRelease, new DeviceEventPayload(ButtonIndex: held)),
            (ZhaClusters.Scenes, 0x05) when received.Fields.TryGetValue("scene_id", out var scene) =>
                (DeviceEventTypeTokens.SceneControllerScene, new DeviceEventPayload(SceneId: ((int)scene).ToString(System.Globalization.CultureInfo.InvariantCulture))),
            _ => (DeviceEventTypeTokens.Raw, new DeviceEventPayload(Raw: $"endpoint_{received.Endpoint}_cluster_{received.Cluster:x4}_command_{received.Command:x2}")),
        };
    }

    private static int? Direction(ZhaRemoteEvent received, string field) =>
        received.Fields.TryGetValue(field, out var mode) ? mode switch { 0 => Up, 1 => Down, _ => null } : null;
}
