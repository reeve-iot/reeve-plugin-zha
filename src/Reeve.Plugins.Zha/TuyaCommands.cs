using Reeve.Adapters.Zha.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAuthoring.Commands;

namespace Reeve.Plugins.Zha;

internal static class TuyaCommands
{
    private const double Dimmest = 1;

    public static List<ZhaStep> Translate(DeviceCommandReader reader, DeviceType type, ZhaDeviceProfile profile, TuyaModel model)
    {
        var device = profile.Device;
        return (type, profile.Description) switch
        {
            (DeviceType.Switch, DiscoveredSwitchDevice relay) => Channels(reader, "switch", relay.Channels, device, model),
            (DeviceType.Outlet, DiscoveredOutletDevice outlet) => Channels(reader, "outlet", outlet.Channels, device, model),
            (DeviceType.Light, DiscoveredLightDevice) => Light(reader, device, model),
            (DeviceType.Cover, DiscoveredCoverDevice) => Cover(reader, device, model),
            (DeviceType.Climate, DiscoveredClimateDevice) => Climate(reader, device, model),
            (DeviceType.Valve, DiscoveredValveDevice) => reader.GetToggle("valve.isOpen") is { } open
                ? [TuyaReadings.Set(device, model, ZhaReadings.Open, open ? 1 : 0)]
                : [],
            _ => throw new InvalidOperationException($"The Zigbee plugin cannot control this device as a {type}."),
        };
    }

    private static List<ZhaStep> Channels(DeviceCommandReader reader, string type, IEnumerable<DiscoveredSwitchChannel> channels, ZhaDevice device, TuyaModel model) =>
    [
        .. channels.Select(channel => (channel.Index, On: reader.GetToggle($"{type}.channels[{channel.Index}].isOn")))
            .Where(channel => channel.On is not null)
            .Select(channel => TuyaReadings.Set(device, model, ZhaReadings.State, channel.On!.Value ? 1 : 0, channel.Index)),
    ];

    private static List<ZhaStep> Light(DeviceCommandReader reader, ZhaDevice device, TuyaModel model)
    {
        var on = reader.GetToggle("light.isOn");
        var brightness = reader.GetNumber("light.brightness");
        if (on == false || brightness is <= 0) return [TuyaReadings.Set(device, model, ZhaReadings.State, 0)];
        var steps = new List<ZhaStep>();
        if (brightness is { } percent) steps.Add(TuyaReadings.Set(device, model, ZhaReadings.Brightness, Math.Clamp(percent, Dimmest, 100)));
        if (on == true || brightness is not null) steps.Add(TuyaReadings.Set(device, model, ZhaReadings.State, 1));
        return steps;
    }

    private static List<ZhaStep> Cover(DeviceCommandReader reader, ZhaDevice device, TuyaModel model)
    {
        var steps = new List<ZhaStep>();
        if (reader.GetToken("cover.state") is { } token)
        {
            steps.Add(TuyaReadings.Choose(device, model, TuyaReadings.CoverAction, token switch
            {
                CoverStateTokens.Open => TuyaReadings.OpenCover,
                CoverStateTokens.Close => TuyaReadings.CloseCover,
                CoverStateTokens.Stop => TuyaReadings.StopCover,
                _ => throw new InvalidOperationException($"A cover cannot be commanded to '{token}'."),
            }));
        }
        if (reader.GetNumber("cover.position") is { } position)
        {
            steps.Add(TuyaReadings.Set(device, model, ZhaReadings.Position, Math.Clamp(position, 0, 100)));
        }
        return steps;
    }

    private static List<ZhaStep> Climate(DeviceCommandReader reader, ZhaDevice device, TuyaModel model)
    {
        var steps = new List<ZhaStep>();
        if (reader.GetToken("climate.mode") is { } token)
        {
            steps.Add(TuyaReadings.Choose(device, model, ZhaReadings.SystemMode, token switch
            {
                ClimateModeTokens.SystemOff => "off",
                ClimateModeTokens.Auto => "auto",
                ClimateModeTokens.Heat => "heat",
                _ => throw new InvalidOperationException($"This thermostat cannot be commanded to the mode '{token}'."),
            }));
        }
        if ((reader.GetNumber("climate.heatingSetpoint") ?? reader.GetNumber("climate.targetTemperature")) is { } target)
        {
            steps.Add(TuyaReadings.Set(device, model, ZhaReadings.HeatingSetpoint, target));
        }
        return steps;
    }
}
