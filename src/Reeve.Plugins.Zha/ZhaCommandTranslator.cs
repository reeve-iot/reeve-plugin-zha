using Reeve.Adapters.Zha.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAuthoring.Commands;
using Reeve.PluginAuthoring.Units;

namespace Reeve.Plugins.Zha;

internal static class ZhaCommandTranslator
{
    private const int HeatingSetpoint = 0x0012;
    private const int CoolingSetpoint = 0x0011;
    private const int SystemMode = 0x001C;
    private const double Immediately = 0;

    private static readonly IReadOnlyDictionary<string, int> Modes = new Dictionary<string, int>(StringComparer.Ordinal)
    {
        [ClimateModeTokens.SystemOff] = 0,
        [ClimateModeTokens.Auto] = 1,
        [ClimateModeTokens.Cool] = 3,
        [ClimateModeTokens.Heat] = 4,
    };

    public static ZhaDeviceCommand Translate(DeviceCommand command, ZhaDeviceProfile profile)
    {
        var reader = new DeviceCommandReader(command);
        var steps = profile.Tuya is { } model ? TuyaCommands.Translate(reader, command.DeviceType, profile, model) : (command.DeviceType, profile.Description) switch
        {
            (DeviceType.Switch, DiscoveredSwitchDevice relay) => Channels(reader, "switch", relay.Channels),
            (DeviceType.Outlet, DiscoveredOutletDevice outlet) => Channels(reader, "outlet", outlet.Channels),
            (DeviceType.Light, DiscoveredLightDevice) => Light(reader, profile),
            (DeviceType.Cover, DiscoveredCoverDevice) => Cover(reader, profile),
            (DeviceType.Lock, DiscoveredLockDevice) => Lock(reader, profile),
            (DeviceType.Climate, DiscoveredClimateDevice) => Climate(reader, profile),
            _ => throw new InvalidOperationException($"The Zigbee plugin cannot control this device as a {command.DeviceType}."),
        };
        return steps.Count > 0
            ? new ZhaDeviceCommand(profile.Device.Ieee, steps)
            : throw new InvalidOperationException("The command names nothing that this Zigbee device can set.");
    }

    private static List<ZhaStep> Channels(DeviceCommandReader reader, string type, IEnumerable<DiscoveredSwitchChannel> channels) =>
    [
        .. channels.Select(channel => (channel.Index, On: reader.GetToggle($"{type}.channels[{channel.Index}].isOn")))
            .Where(channel => channel.On is not null)
            .Select(channel => OnOff(channel.Index, channel.On!.Value)),
    ];

    private static List<ZhaStep> Light(DeviceCommandReader reader, ZhaDeviceProfile profile)
    {
        var steps = new List<ZhaStep>();
        var endpoint = Endpoint(profile, ZhaReadings.State);
        var on = reader.GetToggle("light.isOn");
        var brightness = profile.Has(ZhaReadings.Brightness) ? reader.GetNumber("light.brightness") : null;
        if (on == false || brightness is <= 0) return [OnOff(endpoint, false)];

        if (brightness is { } percent)
        {
            var level = Math.Max(1, UnitConverters.PercentToVendorBrightness(percent, 254));
            steps.Add(Command(Endpoint(profile, ZhaReadings.Brightness), ZhaClusters.Level, "move_to_level_with_on_off", level, Immediately));
        }
        else if (on == true)
        {
            steps.Add(OnOff(endpoint, true));
        }
        if (profile.Has(ZhaReadings.ColorTemperature) && reader.GetNumber("light.colorTemperature") is > 0 and { } kelvin)
        {
            steps.Add(Command(Endpoint(profile, ZhaReadings.ColorTemperature), ZhaClusters.Color, "move_to_color_temperature",
                UnitConverters.KelvinToMireds(kelvin), Immediately));
        }
        if (profile.Has(ZhaReadings.ColorX) && reader.GetColor("light.color") is { } color)
        {
            var (x, y) = color is { Model: ColorModel.Xy, X: { } givenX, Y: { } givenY }
                ? (givenX, givenY)
                : ColorConversion.ToXy(color.Red, color.Green, color.Blue);
            steps.Add(Command(Endpoint(profile, ZhaReadings.ColorX), ZhaClusters.Color, "move_to_color", ToWire(x), ToWire(y), Immediately));
        }
        if (profile.Has(ZhaReadings.ColorHue) && reader.GetColor("light.color") is { } wanted)
        {
            var (hue, saturation) = wanted is { Model: ColorModel.HueSaturation, Hue: { } givenHue, Saturation: { } givenSaturation }
                ? (givenHue, givenSaturation)
                : ColorConversion.ToHue(wanted.Red, wanted.Green, wanted.Blue);
            steps.Add(Command(Endpoint(profile, ZhaReadings.ColorHue), ZhaClusters.Color, "move_to_hue_and_saturation",
                Math.Round(Math.Clamp(hue, 0, 360) * 254 / 360), Math.Round(Math.Clamp(saturation, 0, 100) * 254 / 100), Immediately));
        }
        return steps;
    }

    private static List<ZhaStep> Cover(DeviceCommandReader reader, ZhaDeviceProfile profile)
    {
        var steps = new List<ZhaStep>();
        var endpoint = ZhaDevices.ApplicationEndpoints(profile.Device).First(candidate => candidate.Inputs.Contains(ZhaClusters.WindowCovering)).Id;
        if (reader.GetToken("cover.state") is { } token)
        {
            steps.Add(Command(endpoint, ZhaClusters.WindowCovering, token switch
            {
                CoverStateTokens.Open => "up_open",
                CoverStateTokens.Close => "down_close",
                CoverStateTokens.Stop => "stop",
                _ => throw new InvalidOperationException($"A cover cannot be commanded to '{token}'."),
            }));
        }
        if (profile.Has(ZhaReadings.Position) && reader.GetNumber("cover.position") is { } position)
        {
            steps.Add(Command(endpoint, ZhaClusters.WindowCovering, "go_to_lift_percentage", Closed(position)));
        }
        if (profile.Has(ZhaReadings.Tilt) && reader.GetNumber("cover.tiltPercent") is { } tilt)
        {
            steps.Add(Command(endpoint, ZhaClusters.WindowCovering, "go_to_tilt_percentage", Closed(tilt)));
        }
        return steps;
    }

    private static List<ZhaStep> Lock(DeviceCommandReader reader, ZhaDeviceProfile profile) => reader.GetToken("lock.lockState") switch
    {
        null => [],
        LockStateTokens.Locked => [Command(Endpoint(profile, ZhaReadings.LockState), ZhaClusters.DoorLock, "lock_door")],
        LockStateTokens.Unlocked => [Command(Endpoint(profile, ZhaReadings.LockState), ZhaClusters.DoorLock, "unlock_door")],
        { } token => throw new InvalidOperationException($"A lock cannot be commanded to '{token}'."),
    };

    private static List<ZhaStep> Climate(DeviceCommandReader reader, ZhaDeviceProfile profile)
    {
        var endpoint = Endpoint(profile, ZhaReadings.SystemMode);
        var steps = new List<ZhaStep>();
        if (reader.GetToken("climate.mode") is { } token)
        {
            steps.Add(Modes.TryGetValue(token, out var mode)
                ? Write(endpoint, SystemMode, mode)
                : throw new InvalidOperationException($"A Zigbee thermostat cannot be commanded to the mode '{token}'."));
        }
        var (heats, cools) = (profile.Has(ZhaReadings.HeatingSetpoint), profile.Has(ZhaReadings.CoolingSetpoint));
        var target = reader.GetNumber("climate.targetTemperature");
        if (heats && (reader.GetNumber("climate.heatingSetpoint") ?? target) is { } heating) steps.Add(Write(endpoint, HeatingSetpoint, Hundredths(heating)));
        if (cools && (reader.GetNumber("climate.coolingSetpoint") ?? (heats ? null : target)) is { } cooling) steps.Add(Write(endpoint, CoolingSetpoint, Hundredths(cooling)));
        return steps;
    }

    private static int Endpoint(ZhaDeviceProfile profile, string key) =>
        profile.EndpointOf(key) ?? throw new InvalidOperationException("The device does not have the function that the command names.");

    private static ZhaStep OnOff(int endpoint, bool on) => Command(endpoint, ZhaClusters.OnOff, on ? "on" : "off");

    private static ZhaStep Command(int endpoint, int cluster, string name, params double[] values) => new(endpoint, cluster, name, null, values);

    private static ZhaStep Write(int endpoint, int attribute, double value) => new(endpoint, ZhaClusters.Thermostat, null, attribute, [value]);

    private static double Closed(double openPercent) => Math.Round(100 - Math.Clamp(openPercent, 0, 100));

    private static double Hundredths(double value) => Math.Round(value * 100);

    private static double ToWire(double coordinate) => Math.Round(Math.Clamp(coordinate, 0, 0.996) * 65536);
}
