using Reeve.Adapters.Zha.Contracts;

namespace Reeve.Plugins.Zha;

internal static class ZhaDevices
{
    private const int HomeAutomation = 0x0104;
    private const int LightLink = 0xC05E;

    private static readonly HashSet<(int Profile, int DeviceId)> Lights =
    [
        (HomeAutomation, 0x0100), (HomeAutomation, 0x0101), (HomeAutomation, 0x0102), (HomeAutomation, 0x010C), (HomeAutomation, 0x010D),
        (LightLink, 0x0000), (LightLink, 0x0100), (LightLink, 0x0200), (LightLink, 0x0210), (LightLink, 0x0220),
    ];

    private static readonly HashSet<(int Profile, int DeviceId)> ColorLights =
        [(HomeAutomation, 0x0102), (HomeAutomation, 0x010D), (LightLink, 0x0200), (LightLink, 0x0210)];

    private static readonly HashSet<(int Profile, int DeviceId)> ColorTemperatureLights =
        [(HomeAutomation, 0x010C), (HomeAutomation, 0x010D), (LightLink, 0x0210), (LightLink, 0x0220)];

    private static readonly HashSet<(int Profile, int DeviceId)> Outlets =
        [(HomeAutomation, 0x0009), (HomeAutomation, 0x0051), (HomeAutomation, 0x010A), (HomeAutomation, 0x010B), (LightLink, 0x0010), (LightLink, 0x0110)];

    private static readonly int[] RemoteClusters = [ZhaClusters.OnOff, ZhaClusters.Level, ZhaClusters.Scenes];

    public static IEnumerable<ZhaEndpoint> ApplicationEndpoints(ZhaDevice device) =>
        device.Endpoints.Where(endpoint => endpoint.Profile is HomeAutomation or LightLink).OrderBy(endpoint => endpoint.Id);

    public static bool IsLight(ZhaEndpoint endpoint) =>
        endpoint.Inputs.Contains(ZhaClusters.OnOff)
        && !IsOutlet(endpoint)
        && (Lights.Contains((endpoint.Profile, endpoint.DeviceId)) || endpoint.Inputs.Contains(ZhaClusters.Color) || endpoint.Inputs.Contains(ZhaClusters.Level));

    public static bool IsOutlet(ZhaEndpoint endpoint) => Outlets.Contains((endpoint.Profile, endpoint.DeviceId));

    public static bool IsColorLight(ZhaDevice device, int endpoint) => IsKnownAs(ColorLights, device, endpoint);

    public static bool IsColorTemperatureLight(ZhaDevice device, int endpoint) => IsKnownAs(ColorTemperatureLights, device, endpoint);

    public static IReadOnlyList<(int? Endpoint, ZhaDevice Device)> PartsOf(ZhaDevice device)
    {
        if (TuyaReadings.ModelOf(device) is not null) return [(null, device)];
        var covers = ApplicationEndpoints(device).Where(endpoint => endpoint.Inputs.Contains(ZhaClusters.WindowCovering)).ToList();
        var repeated = (covers.Count > 0 ? covers : ApplicationEndpoints(device).Where(IsLight)).Skip(1).ToList();
        return
        [
            (null, device with { Endpoints = [.. device.Endpoints.Except(repeated)] }),
            .. repeated.Select(endpoint => ((int?)endpoint.Id, device with { Endpoints = [endpoint] })),
        ];
    }

    public static IEnumerable<ZhaEndpoint> RemoteEndpoints(ZhaDevice device) =>
        ApplicationEndpoints(device).Where(endpoint => RemoteClusters.Any(endpoint.Outputs.Contains));

    public static string NameOf(ZhaDevice device)
    {
        var name = string.Join(' ', new[] { device.Manufacturer, device.Model }.Where(part => !string.IsNullOrWhiteSpace(part)));
        return name.Length > 0 ? name : $"Zigbee device {device.Ieee}";
    }

    private static bool IsKnownAs(HashSet<(int, int)> kinds, ZhaDevice device, int endpoint) =>
        device.Endpoints.Any(candidate => candidate.Id == endpoint && kinds.Contains((candidate.Profile, candidate.DeviceId)));
}
