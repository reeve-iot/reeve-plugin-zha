using Reeve.Adapters.Zha.Contracts;
using Reeve.PluginAuthoring.Units;

namespace Reeve.Plugins.Zha;

internal enum ReadingUse
{
    Primary,
    Measurement,
    Flag,
}

internal sealed record ReadingRule(
    int Cluster,
    string Key,
    string Name,
    string? Unit,
    ReadingUse Use,
    Func<EndpointReadings, double?> Read,
    Func<EndpointReadings, bool>? Applies = null);

internal sealed record BoundReading(string Key, int Endpoint, ReadingRule Rule);

internal readonly record struct EndpointReadings(ZhaDevice Device, int Endpoint, IReadOnlyDictionary<string, double> Values)
{
    private static readonly IReadOnlyDictionary<string, double> None = new Dictionary<string, double>();

    public static EndpointReadings Without(ZhaDevice device, int endpoint) => new(device, endpoint, None);

    public double? Value(int cluster, int attribute) =>
        Values.TryGetValue(ZhaAttributeKey.Of(Endpoint, cluster, attribute), out var value) ? value : null;

    public double? Trait(int cluster, int attribute) =>
        Device.Traits.TryGetValue(ZhaAttributeKey.Of(Endpoint, cluster, attribute), out var value) ? value : null;

    public double? Scaled(int cluster, int attribute, int multiplier, int divisor) =>
        Value(cluster, attribute) * Trait(cluster, multiplier) / Trait(cluster, divisor);

    public bool HasScale(int cluster, int multiplier, int divisor) =>
        Trait(cluster, multiplier) is > 0 && Trait(cluster, divisor) is > 0;

    public bool? Bit(int cluster, int attribute, int mask) =>
        Value(cluster, attribute) is { } bits ? ((long)bits & mask) != 0 : null;
}

internal static class ZhaReadings
{
    private const int MeasuredValue = 0x0000;
    private const int ZoneAlarms = 0b0011;
    private const int ZoneTamper = 0b0100;
    private const int ZoneBatteryLow = 0b1000;
    private const int KilowattHours = 0;
    private const int HueCapability = 0x01;
    private const int XyCapability = 0x08;
    private const int TemperatureCapability = 0x10;

    public const string State = "state";
    public const string Brightness = "brightness";
    public const string ColorTemperature = "color_temperature";
    public const string ColorX = "color_x";
    public const string ColorY = "color_y";
    public const string ColorMode = "color_mode";
    public const string ColorHue = "color_hue";
    public const string ColorSaturation = "color_saturation";
    public const string Position = "position";
    public const string Tilt = "tilt";
    public const string LockState = "lock_state";
    public const string LocalTemperature = "local_temperature";
    public const string HeatingSetpoint = "heating_setpoint";
    public const string CoolingSetpoint = "cooling_setpoint";
    public const string SystemMode = "system_mode";
    public const string RunningState = "running_state";
    public const string Battery = "battery";
    public const string BatteryLow = "battery_low";
    public const string Temperature = "temperature";
    public const string Humidity = "humidity";
    public const string Illuminance = "illuminance";
    public const string Pressure = "pressure";
    public const string Flow = "flow";
    public const string SoilMoisture = "soil_moisture";
    public const string CarbonDioxide = "co2";
    public const string Pm25 = "pm25";
    public const string Occupancy = "occupancy";
    public const string Power = "power";
    public const string Energy = "energy";
    public const string Voltage = "voltage";
    public const string Current = "current";
    public const string Motion = "motion";
    public const string Contact = "contact";
    public const string Leak = "leak";
    public const string Smoke = "smoke";
    public const string CarbonMonoxide = "carbon_monoxide";
    public const string Vibration = "vibration";
    public const string Alarm = "alarm";
    public const string Tamper = "tamper";
    public const string Gas = "gas";
    public const string Open = "open";

    private static readonly IReadOnlyDictionary<int, (string Key, string Name)> ZoneTypes = new Dictionary<int, (string, string)>
    {
        [0x000D] = (Motion, "Motion"),
        [0x0015] = (Contact, "Contact open"),
        [0x0028] = (Smoke, "Smoke"),
        [0x002A] = (Leak, "Leak"),
        [0x002B] = (CarbonMonoxide, "Carbon monoxide"),
        [0x002D] = (Vibration, "Vibration"),
    };

    public static IReadOnlyList<ReadingRule> Rules { get; } =
    [
        new(ZhaClusters.OnOff, State, "State", null, ReadingUse.Primary, on => on.Value(ZhaClusters.OnOff, 0x0000)),
        new(ZhaClusters.Level, Brightness, "Brightness", "%", ReadingUse.Primary,
            on => on.Value(ZhaClusters.Level, 0x0000) is { } level ? UnitConverters.VendorBrightnessToPercent(level, 254) : null),
        new(ZhaClusters.Color, ColorTemperature, "Color temperature", "K", ReadingUse.Primary,
            on => on.Value(ZhaClusters.Color, 0x0007) is > 0 and { } mireds ? UnitConverters.MiredsToKelvin(mireds) : null, HasColorTemperature),
        new(ZhaClusters.Color, ColorX, "Color x", null, ReadingUse.Primary, on => on.Value(ZhaClusters.Color, 0x0003) / 65536, HasColor),
        new(ZhaClusters.Color, ColorY, "Color y", null, ReadingUse.Primary, on => on.Value(ZhaClusters.Color, 0x0004) / 65536, HasColor),
        new(ZhaClusters.Color, ColorHue, "Color hue", "°", ReadingUse.Primary, on => on.Value(ZhaClusters.Color, 0x0000) * 360 / 254, HasOnlyHue),
        new(ZhaClusters.Color, ColorSaturation, "Color saturation", "%", ReadingUse.Primary, on => on.Value(ZhaClusters.Color, 0x0001) * 100 / 254, HasOnlyHue),
        new(ZhaClusters.Color, ColorMode, "Color mode", null, ReadingUse.Primary, on => on.Value(ZhaClusters.Color, 0x0008)),
        new(ZhaClusters.WindowCovering, Position, "Position", "%", ReadingUse.Primary, on => 100 - on.Value(ZhaClusters.WindowCovering, 0x0008), HasLift),
        new(ZhaClusters.WindowCovering, Tilt, "Tilt", "%", ReadingUse.Primary, on => 100 - on.Value(ZhaClusters.WindowCovering, 0x0009), HasTilt),
        new(ZhaClusters.DoorLock, LockState, "Lock state", null, ReadingUse.Primary, on => on.Value(ZhaClusters.DoorLock, 0x0000)),
        new(ZhaClusters.Thermostat, LocalTemperature, "Current temperature", "°C", ReadingUse.Primary, on => on.Value(ZhaClusters.Thermostat, 0x0000) / 100),
        new(ZhaClusters.Thermostat, HeatingSetpoint, "Heating setpoint", "°C", ReadingUse.Primary, on => on.Value(ZhaClusters.Thermostat, 0x0012) / 100, CanHeat),
        new(ZhaClusters.Thermostat, CoolingSetpoint, "Cooling setpoint", "°C", ReadingUse.Primary, on => on.Value(ZhaClusters.Thermostat, 0x0011) / 100, CanCool),
        new(ZhaClusters.Thermostat, SystemMode, "Mode", null, ReadingUse.Primary, on => on.Value(ZhaClusters.Thermostat, 0x001C)),
        new(ZhaClusters.Thermostat, RunningState, "Running state", null, ReadingUse.Primary, on => on.Value(ZhaClusters.Thermostat, 0x0029)),

        new(ZhaClusters.Power, Battery, "Battery", "%", ReadingUse.Measurement, on => on.Value(ZhaClusters.Power, 0x0021) / 2),
        new(ZhaClusters.Temperature, Temperature, "Temperature", "°C", ReadingUse.Measurement, on => on.Value(ZhaClusters.Temperature, MeasuredValue) / 100),
        new(ZhaClusters.Humidity, Humidity, "Humidity", "%", ReadingUse.Measurement, on => on.Value(ZhaClusters.Humidity, MeasuredValue) / 100),
        new(ZhaClusters.Pressure, Pressure, "Pressure", "hPa", ReadingUse.Measurement, on => on.Value(ZhaClusters.Pressure, MeasuredValue)),
        new(ZhaClusters.Illuminance, Illuminance, "Illuminance", "lx", ReadingUse.Measurement, on => ToLux(on.Value(ZhaClusters.Illuminance, MeasuredValue))),
        new(ZhaClusters.Flow, Flow, "Flow", "m³/h", ReadingUse.Measurement, on => on.Value(ZhaClusters.Flow, MeasuredValue) / 10),
        new(ZhaClusters.SoilMoisture, SoilMoisture, "Soil moisture", "%", ReadingUse.Measurement, on => on.Value(ZhaClusters.SoilMoisture, MeasuredValue) / 100),
        new(ZhaClusters.CarbonDioxide, CarbonDioxide, "Carbon dioxide", "ppm", ReadingUse.Measurement,
            on => on.Value(ZhaClusters.CarbonDioxide, MeasuredValue) is { } share ? Math.Round(share * 1_000_000) : null),
        new(ZhaClusters.Pm25, Pm25, "PM2.5", "µg/m³", ReadingUse.Measurement, on => on.Value(ZhaClusters.Pm25, MeasuredValue)),
        new(ZhaClusters.Occupancy, Occupancy, "Occupancy", null, ReadingUse.Flag, on => Flag(on.Bit(ZhaClusters.Occupancy, 0x0000, 1))),

        new(ZhaClusters.ElectricalMeasurement, Power, "Power", "W", ReadingUse.Measurement,
            on => on.Scaled(ZhaClusters.ElectricalMeasurement, 0x050B, 0x0604, 0x0605), on => on.HasScale(ZhaClusters.ElectricalMeasurement, 0x0604, 0x0605)),
        new(ZhaClusters.ElectricalMeasurement, Voltage, "Voltage", "V", ReadingUse.Measurement,
            on => on.Scaled(ZhaClusters.ElectricalMeasurement, 0x0505, 0x0600, 0x0601), on => on.HasScale(ZhaClusters.ElectricalMeasurement, 0x0600, 0x0601)),
        new(ZhaClusters.ElectricalMeasurement, Current, "Current", "A", ReadingUse.Measurement,
            on => on.Scaled(ZhaClusters.ElectricalMeasurement, 0x0508, 0x0602, 0x0603), on => on.HasScale(ZhaClusters.ElectricalMeasurement, 0x0602, 0x0603)),
        new(ZhaClusters.Metering, Power, "Power", "W", ReadingUse.Measurement,
            on => on.Scaled(ZhaClusters.Metering, 0x0400, 0x0301, 0x0302) * 1000, MetersElectricity),
        new(ZhaClusters.Metering, Energy, "Energy", "kWh", ReadingUse.Measurement,
            on => on.Scaled(ZhaClusters.Metering, 0x0000, 0x0301, 0x0302), MetersElectricity),

        .. ZoneTypes.Select(zone => ZoneRule(zone.Value.Key, zone.Value.Name, ZoneAlarms, on => on.Device.ZoneType == zone.Key)),
        ZoneRule(Alarm, "Alarm", ZoneAlarms, on => on.Device.ZoneType is not { } zone || !ZoneTypes.ContainsKey(zone)),
        ZoneRule(Tamper, "Tamper", ZoneTamper),
        ZoneRule(BatteryLow, "Battery low", ZoneBatteryLow),
    ];

    public static IReadOnlyList<BoundReading> Bind(ZhaDevice device)
    {
        if (TuyaReadings.Of(device) is { } tuya) return tuya;
        var bound = new List<BoundReading>();
        var taken = new HashSet<string>(StringComparer.Ordinal);
        foreach (var endpoint in ZhaDevices.ApplicationEndpoints(device))
        {
            var onEndpoint = new HashSet<string>(StringComparer.Ordinal);
            var shape = EndpointReadings.Without(device, endpoint.Id);
            foreach (var rule in Rules.Where(rule => endpoint.Inputs.Contains(rule.Cluster) && rule.Applies?.Invoke(shape) != false))
            {
                if (!onEndpoint.Add(rule.Key)) continue;
                var key = taken.Add(rule.Key) ? rule.Key : $"{rule.Key}_ep{endpoint.Id}";
                bound.Add(new BoundReading(key, endpoint.Id, rule));
            }
        }
        return bound;
    }

    private static ReadingRule ZoneRule(string key, string name, int mask, Func<EndpointReadings, bool>? applies = null) =>
        new(ZhaClusters.IasZone, key, name, null, ReadingUse.Flag, on => Flag(on.Bit(ZhaClusters.IasZone, 0x0002, mask)), applies);

    private static double? Flag(bool? value) => value is { } flag ? (flag ? 1 : 0) : null;

    private static double? ToLux(double? raw) => raw switch
    {
        null => null,
        0 => 0,
        { } value => Math.Round(Math.Pow(10, (value - 1) / 10000), 1),
    };

    private static bool MetersElectricity(EndpointReadings on) =>
        on.Trait(ZhaClusters.Metering, 0x0300) == KilowattHours && on.HasScale(ZhaClusters.Metering, 0x0301, 0x0302);

    private static bool HasLift(EndpointReadings on) => on.Trait(ZhaClusters.WindowCovering, 0x0000) is not 7;

    private static bool HasTilt(EndpointReadings on) => on.Trait(ZhaClusters.WindowCovering, 0x0000) is 6 or 7 or 8;

    private static bool CanHeat(EndpointReadings on) => on.Trait(ZhaClusters.Thermostat, 0x001B) is not (0 or 1);

    private static bool CanCool(EndpointReadings on) => on.Trait(ZhaClusters.Thermostat, 0x001B) is 0 or 1 or 4 or 5;

    private static bool HasColor(EndpointReadings on) =>
        on.Trait(ZhaClusters.Color, 0x400A) is > 0 and { } bits
            ? ((int)bits & XyCapability) != 0
            : ZhaDevices.IsColorLight(on.Device, on.Endpoint);

    private static bool HasOnlyHue(EndpointReadings on) =>
        on.Trait(ZhaClusters.Color, 0x400A) is > 0 and { } bits && ((int)bits & (HueCapability | XyCapability)) == HueCapability;

    private static bool HasColorTemperature(EndpointReadings on) =>
        on.Trait(ZhaClusters.Color, 0x400A) is > 0 and { } bits
            ? ((int)bits & TemperatureCapability) != 0
            : ZhaDevices.IsColorTemperatureLight(on.Device, on.Endpoint);
}
