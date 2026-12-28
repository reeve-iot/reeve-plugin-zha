using System.Globalization;
using System.Text.Json;
using Reeve.Adapters.Zha.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAuthoring.Units;
using static Reeve.Plugins.Zha.ZhaReadings;

namespace Reeve.Plugins.Zha;

internal sealed class ZhaDeviceProfile
{
    private const string ColorRed = "color_red";
    private const string ColorGreen = "color_green";
    private const string ColorBlue = "color_blue";
    private const string Mode = "mode";
    private const string Running = "running";
    private const int TemperatureMode = 2;

    private static readonly IReadOnlyDictionary<int, string> LockStates = new Dictionary<int, string>
    {
        [0] = LockStateTokens.Unknown,
        [1] = LockStateTokens.Locked,
        [2] = LockStateTokens.Unlocked,
        [3] = LockStateTokens.Unlatched,
    };

    internal static readonly IReadOnlyDictionary<int, string> ThermostatModes = new Dictionary<int, string>
    {
        [0] = ClimateModeTokens.SystemOff,
        [1] = ClimateModeTokens.Auto,
        [3] = ClimateModeTokens.Cool,
        [4] = ClimateModeTokens.Heat,
        [5] = ClimateModeTokens.Heat,
        [7] = ClimateModeTokens.FanOnly,
        [8] = ClimateModeTokens.Dry,
    };

    private readonly ZhaDevice _device;
    private readonly IReadOnlyList<BoundReading> _readings;
    private readonly Dictionary<string, BoundReading> _byKey;

    private ZhaDeviceProfile(ZhaDevice device, string sourceId, string? name)
    {
        _device = device;
        Tuya = TuyaReadings.ModelOf(device);
        _readings = Bind(device);
        _byKey = _readings.ToDictionary(reading => reading.Key, StringComparer.Ordinal);
        Description = Describe(sourceId, name ?? ZhaDevices.NameOf(device));
    }

    public ZhaDevice Device => _device;

    public TypedDiscoveredDevice Description { get; }

    public static ZhaDeviceProfile Of(ZhaDevice device, string sourceId, string? name = null) => new(device, sourceId, name);

    public int? EndpointOf(string key) => _byKey.TryGetValue(key, out var reading) ? reading.Endpoint : null;

    public bool Has(string key) => _byKey.ContainsKey(key);

    public TuyaModel? Tuya { get; }

    private DeviceType Kind(List<ZhaEndpoint> endpoints)
    {
        if (Tuya is not null) return Enum.Parse<DeviceType>(Tuya.Type);
        if (endpoints.Any(endpoint => endpoint.Inputs.Contains(ZhaClusters.WindowCovering))) return DeviceType.Cover;
        if (endpoints.Any(endpoint => endpoint.Inputs.Contains(ZhaClusters.DoorLock))) return DeviceType.Lock;
        if (endpoints.Any(endpoint => endpoint.Inputs.Contains(ZhaClusters.Thermostat))) return DeviceType.Climate;
        if (endpoints.Any(ZhaDevices.IsLight)) return DeviceType.Light;
        if (Has(State)) return endpoints.Any(ZhaDevices.IsOutlet) || Has(Power) || Has(Energy) ? DeviceType.Outlet : DeviceType.Switch;
        if (Has(Smoke) || Has(CarbonMonoxide)) return DeviceType.SmokeCoDetector;
        if (_readings.Any(reading => reading.Rule.Key is not (Battery or BatteryLow or Tamper or Alarm))) return DeviceType.Sensor;
        return ZhaRemote.ChannelsOf(_device).Count > 0 ? DeviceType.SceneController : DeviceType.Unknown;
    }

    private TypedDiscoveredDevice Describe(string sourceId, string name)
    {
        switch (Kind([.. ZhaDevices.ApplicationEndpoints(_device)]))
        {
            case DeviceType.Cover:
                return new DiscoveredCoverDevice(sourceId, name, null,
                    Number(Position, controllable: true) ?? new DiscoveredNumericFeature(Position, "Position", IsControllable: false, 0, 100, 1, "%"),
                    StateControl: new DiscoveredEnumFeature(State, "State", IsControllable: true, [CoverStateTokens.Open, CoverStateTokens.Close, CoverStateTokens.Stop]),
                    BatteryLow: Toggle(BatteryLow),
                    TiltPercent: Number(Tilt, controllable: true),
                    UnmappedProperties: Others(BatteryLow));
            case DeviceType.Lock:
                return new DiscoveredLockDevice(sourceId, name, null,
                    new DiscoveredEnumFeature(LockState, "Lock state", IsControllable: true, [LockStateTokens.Locked, LockStateTokens.Unlocked]),
                    Number(Battery), Toggle(BatteryLow), Others(Battery, BatteryLow));
            case DeviceType.Climate:
                return DescribeClimate(sourceId, name);
            case DeviceType.Light:
                return DescribeLight(sourceId, name);
            case DeviceType.Outlet:
                return new DiscoveredOutletDevice(sourceId, name, null, Channels(), Number(Power), Number(Voltage), Number(Current), Number(Energy),
                    Others(Power, Voltage, Current, Energy));
            case DeviceType.Switch:
                return new DiscoveredSwitchDevice(sourceId, name, null, Channels(), UnmappedProperties: Others());
            case DeviceType.Valve:
                return new DiscoveredValveDevice(sourceId, name, null, new DiscoveredToggleFeature(Open, "Open", IsControllable: true),
                    BatteryLow: Toggle(BatteryLow), UnmappedProperties: Others(BatteryLow));
            case DeviceType.SmokeCoDetector:
                return new DiscoveredSmokeCoDetectorDevice(sourceId, name, null, Toggle(Smoke), Toggle(CarbonMonoxide),
                    BatteryLevel: Number(Battery), BatteryLow: Toggle(BatteryLow),
                    UnmappedProperties: Others(Smoke, CarbonMonoxide, Battery, BatteryLow));
            case DeviceType.GasDetector:
                return new DiscoveredGasDetectorDevice(sourceId, name, null, Toggle(Gas), BatteryLevel: Number(Battery), BatteryLow: Toggle(BatteryLow),
                    UnmappedProperties: Others(Gas, Battery, BatteryLow));
            case DeviceType.Sensor:
                return DescribeSensor(sourceId, name);
            case DeviceType.SceneController:
                var channels = ZhaRemote.ChannelsOf(_device);
                return new DiscoveredSceneControllerDevice(sourceId, name, null,
                    [.. channels.SelectMany(channel => channel.AvailableEventTypes).Distinct(StringComparer.Ordinal)],
                    Others(Battery, BatteryLow), Number(Battery), Toggle(BatteryLow), channels);
            default:
                return new DiscoveredUnknownDevice(sourceId, name, null, Others());
        }
    }

    private DiscoveredLightDevice DescribeLight(string sourceId, string name)
    {
        var temperature = Number(ColorTemperature, controllable: true);
        if (temperature is not null && EndpointOf(ColorTemperature) is { } endpoint)
        {
            var shape = EndpointReadings.Without(_device, endpoint);
            temperature = temperature with
            {
                MinValue = shape.Trait(ZhaClusters.Color, 0x400C) is > 0 and { } warmest ? UnitConverters.MiredsToKelvin(warmest) : null,
                MaxValue = shape.Trait(ZhaClusters.Color, 0x400B) is > 0 and { } coldest ? UnitConverters.MiredsToKelvin(coldest) : null,
            };
        }
        return new DiscoveredLightDevice(sourceId, name, null,
            new DiscoveredToggleFeature(State, "State", IsControllable: true),
            Number(Brightness, controllable: true),
            temperature,
            Has(ColorX) || Has(ColorHue) ? new DiscoveredColorFeature(ColorRed, ColorGreen, ColorBlue, "Color", IsControllable: true) : null,
            UnmappedProperties: Others());
    }

    private DiscoveredClimateDevice DescribeClimate(string sourceId, string name)
    {
        var modes = new List<string> { ClimateModeTokens.SystemOff };
        if (Has(HeatingSetpoint)) modes.Add(ClimateModeTokens.Heat);
        if (Has(CoolingSetpoint)) modes.Add(ClimateModeTokens.Cool);
        if (Tuya is null ? Has(HeatingSetpoint) && Has(CoolingSetpoint) : Tuya.Datapoints.Any(datapoint => datapoint.Reading == SystemMode && datapoint.Values?.ContainsKey("auto") == true)) modes.Add(ClimateModeTokens.Auto);
        return new DiscoveredClimateDevice(sourceId, name, null,
            CurrentTemperature: Number(LocalTemperature),
            TargetTemperature: Number(TargetKey, controllable: true),
            Mode: new DiscoveredEnumFeature(Mode, "Mode", IsControllable: Tuya is null || TuyaReadings.CanSet(Tuya, SystemMode), modes),
            RunningState: !Has(RunningState) ? null : new DiscoveredEnumFeature(Running, "Running state", IsControllable: false,
                [ClimateRunningStateTokens.Idle, ClimateRunningStateTokens.Heat, ClimateRunningStateTokens.Cool, ClimateRunningStateTokens.Fan]),
            BatteryLow: Toggle(BatteryLow),
            UnmappedProperties: Others(Battery, BatteryLow, Humidity),
            HeatingSetpoint: Number(HeatingSetpoint, controllable: true),
            CoolingSetpoint: Number(CoolingSetpoint, controllable: true),
            CurrentHumidity: Number(Humidity),
            BatteryLevel: Number(Battery));
    }

    private string TargetKey => Has(HeatingSetpoint) ? HeatingSetpoint : CoolingSetpoint;

    private DiscoveredSwitchChannel[] Channels()
    {
        var bound = _readings.Where(reading => reading.Rule.Key == State).ToList();
        return
        [
            .. bound.Select(reading => new DiscoveredSwitchChannel(
                reading.Endpoint, bound.Count == 1 ? "Switch" : $"Channel {reading.Endpoint}", reading.Key, IsControllable: true)
            {
                SourceId = reading.Endpoint.ToString(CultureInfo.InvariantCulture),
            }),
        ];
    }

    private DiscoveredSensorDevice DescribeSensor(string sourceId, string name) => new(sourceId, name, null,
        Temperature: Number(Temperature), Humidity: Number(Humidity), Illuminance: Number(Illuminance),
        MotionDetected: Toggle(Motion), BatteryLow: Toggle(BatteryLow), BatteryLevel: Number(Battery),
        UnmappedProperties: Others(SensorKeys),
        ContactOpen: Toggle(Contact), Co2: Number(CarbonDioxide), Pm25: Number(Pm25), SoilMoisture: Number(SoilMoisture),
        Power: Number(Power), Energy: Number(Energy), Voltage: Number(Voltage), Current: Number(Current),
        OccupancyDetected: Toggle(Occupancy), LeakDetected: Toggle(Leak), VibrationDetected: Toggle(Vibration),
        TamperDetected: Toggle(Tamper), Pressure: Number(Pressure))
    {
        Flow = Number(Flow),
    };

    private static readonly string[] SensorKeys =
    [
        Temperature, Humidity, Illuminance, Motion, BatteryLow, Battery, Contact, CarbonDioxide, Pm25, SoilMoisture, Power, Energy, Voltage,
        Current, Occupancy, Leak, Vibration, Tamper, Pressure, Flow,
    ];

    private DiscoveredNumericFeature? Number(string key, bool controllable = false) =>
        !_byKey.TryGetValue(key, out var reading) ? null
        : reading.Rule.Unit == "%" ? new DiscoveredNumericFeature(key, reading.Rule.Name, controllable, 0, 100, 1, "%")
        : new DiscoveredNumericFeature(key, reading.Rule.Name, controllable, Unit: reading.Rule.Unit);

    private DiscoveredToggleFeature? Toggle(string key) =>
        _byKey.TryGetValue(key, out var reading) ? new DiscoveredToggleFeature(key, reading.Rule.Name, IsControllable: false) : null;

    private DiscoveredUnmappedProperty[]? Others(params string[] mapped)
    {
        DiscoveredUnmappedProperty[] others =
        [
            .. _readings.Where(reading => reading.Rule.Use != ReadingUse.Primary && !mapped.Contains(reading.Key))
                .Select(reading => new DiscoveredUnmappedProperty(reading.Key,
                    reading.Key == reading.Rule.Key ? reading.Rule.Name : $"{reading.Rule.Name} (endpoint {reading.Endpoint})",
                    IsControllable: false, reading.Rule.Use == ReadingUse.Flag ? "boolean" : "number", Unit: reading.Rule.Unit)),
        ];
        return others.Length == 0 ? null : others;
    }

    public (CanonicalDevice? State, string Json) Read(IReadOnlyDictionary<string, double> readings, bool online, DateTimeOffset? at)
    {
        var values = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var reading in _readings)
        {
            if (reading.Rule.Read(new EndpointReadings(_device, reading.Endpoint, readings)) is { } value) values[reading.Key] = value;
        }
        var json = JsonSerializer.Serialize(values, ZhaPluginJson.Default.DictionaryStringDouble);
        return (values.Count == 0 ? null : ToCanonical(new Values(values), online, at), json);
    }

    private CanonicalDevice? ToCanonical(Values values, bool online, DateTimeOffset? at)
    {
        var (id, source, name) = (Guid.Empty, Description.SourceId, Description.FriendlyName);
        switch (Description)
        {
            case DiscoveredCoverDevice cover:
                return new CoverDevice(id, source, name, online, at, values.Whole(Position), BatteryLow: values.Flag(BatteryLow),
                    TiltPercent: values.Whole(Tilt), UnmappedProperties: Others(cover, values));
            case DiscoveredLockDevice door:
                return values.Whole(LockState) is { } raw
                    ? new LockDevice(id, source, name, online, at, LockStates.GetValueOrDefault(raw, LockStateTokens.Unknown),
                        values[Battery], values.Flag(BatteryLow), Others(door, values))
                    : null;
            case DiscoveredClimateDevice climate:
                return new ClimateDevice(id, source, name, online, at,
                    CurrentTemperature: values[LocalTemperature], TargetTemperature: values[TargetKey],
                    Mode: values.Whole(SystemMode) is { } mode ? ThermostatModes.GetValueOrDefault(mode) : null,
                    RunningState: values.Whole(RunningState) is { } running ? RunningToken(running) : null,
                    BatteryLow: values.Flag(BatteryLow), UnmappedProperties: Others(climate, values),
                    HeatingSetpoint: values[HeatingSetpoint], CoolingSetpoint: values[CoolingSetpoint],
                    CurrentHumidity: values[Humidity], BatteryLevel: values[Battery]);
            case DiscoveredLightDevice light:
                return values.Flag(State) is { } lit
                    ? new LightDevice(id, source, name, online, at, lit, values.Whole(Brightness),
                        values.Whole(ColorMode) is TemperatureMode or null ? values.Whole(ColorTemperature) : null,
                        values.Whole(ColorMode) is not TemperatureMode ? ReadColor(values) : null,
                        UnmappedProperties: Others(light, values))
                    : null;
            case DiscoveredOutletDevice outlet:
                var sockets = outlet.Channels.Where(channel => values.Flag(channel.StateKey) is not null)
                    .Select(channel => new OutletChannel(channel.Index, values.Flag(channel.StateKey)!.Value, Label: channel.Name)).ToList();
                return sockets.Count == 0 ? null : new OutletDevice(id, source, name, online, at, sockets,
                    new PowerSpec(values[Power], values[Energy] * 1000, values[Voltage], values[Current]), Others(outlet, values));
            case DiscoveredSwitchDevice relay:
                var relays = relay.Channels.Where(channel => values.Flag(channel.StateKey) is not null)
                    .Select(channel => new SwitchChannel(channel.Index, values.Flag(channel.StateKey)!.Value, channel.Name)).ToList();
                return relays.Count == 0 ? null : new SwitchDevice(id, source, name, online, at, relays, UnmappedProperties: Others(relay, values));
            case DiscoveredSceneControllerDevice remote:
                return values[Battery] is null && values.Flag(BatteryLow) is null
                    ? null
                    : new SceneControllerDevice(id, source, name, online, at, Others(remote, values), values[Battery], values.Flag(BatteryLow));
            case DiscoveredValveDevice valve:
                return values.Flag(Open) is { } open
                    ? new ValveDevice(id, source, name, online, at, open, BatteryLow: values.Flag(BatteryLow), UnmappedProperties: Others(valve, values))
                    : null;
            case DiscoveredGasDetectorDevice detector:
                return new GasDetectorDevice(id, source, name, online, at, values.Flag(Gas), BatteryLevel: values[Battery],
                    BatteryLow: values.Flag(BatteryLow), UnmappedProperties: Others(detector, values));
            case DiscoveredSmokeCoDetectorDevice detector:
                return new SmokeCoDetectorDevice(id, source, name, online, at, values.Flag(Smoke), values.Flag(CarbonMonoxide),
                    BatteryLevel: values[Battery], BatteryLow: values.Flag(BatteryLow), UnmappedProperties: Others(detector, values));
            case DiscoveredSensorDevice sensor:
                return new SensorDevice(id, source, name, online, at,
                    Temperature: values[Temperature], Humidity: values[Humidity], Illuminance: values[Illuminance], Pressure: values[Pressure],
                    MotionDetected: values.Flag(Motion), BatteryLevel: values[Battery], BatteryLow: values.Flag(BatteryLow),
                    UnmappedProperties: Others(sensor, values), ContactOpen: values.Flag(Contact), Co2: values[CarbonDioxide], Pm25: values[Pm25],
                    SoilMoisture: values[SoilMoisture], Power: values[Power], Energy: values[Energy] * 1000, Voltage: values[Voltage],
                    Current: values[Current], OccupancyDetected: values.Flag(Occupancy), LeakDetected: values.Flag(Leak),
                    VibrationDetected: values.Flag(Vibration), TamperDetected: values.Flag(Tamper))
                {
                    Flow = values[Flow],
                };
            default:
                return null;
        }
    }

    private static string RunningToken(int bits) =>
        (bits & 0b001) != 0 ? ClimateRunningStateTokens.Heat
        : (bits & 0b010) != 0 ? ClimateRunningStateTokens.Cool
        : (bits & 0b100) != 0 ? ClimateRunningStateTokens.Fan
        : ClimateRunningStateTokens.Idle;

    private static ColorValue? ReadColor(Values values)
    {
        if (values[ColorHue] is { } hue && values[ColorSaturation] is { } saturation)
        {
            var shown = ColorConversion.FromHue(hue, saturation);
            return new ColorValue(shown.Red, shown.Green, shown.Blue, ColorModel.HueSaturation, Hue: hue, Saturation: saturation);
        }
        if (values[ColorX] is not { } x || values[ColorY] is not { } y) return null;
        var (red, green, blue) = ColorConversion.ToRgb(x, y);
        return new ColorValue(red, green, blue, ColorModel.Xy, X: x, Y: y);
    }

    private static List<CanonicalUnmappedProperty>? Others(TypedDiscoveredDevice described, Values values) =>
        described.UnmappedProperties?.Select(property =>
        {
            var flag = property.ValueType == "boolean";
            var current = flag
                ? values.Flag(property.Key) switch { true => "true", false => "false", null => null }
                : values[property.Key]?.ToString(CultureInfo.InvariantCulture);
            return new CanonicalUnmappedProperty(property.Key, flag ? UnmappedPropertyValueType.Boolean : UnmappedPropertyValueType.Number,
                current, property.DisplayName, Unit: property.Unit);
        }).ToList();

    private readonly record struct Values(IReadOnlyDictionary<string, double> All)
    {
        public double? this[string key] => All.TryGetValue(key, out var value) ? value : null;

        public int? Whole(string key) => this[key] is { } value ? (int)Math.Round(value) : null;

        public bool? Flag(string key) => this[key] is { } value ? value != 0 : null;
    }
}
