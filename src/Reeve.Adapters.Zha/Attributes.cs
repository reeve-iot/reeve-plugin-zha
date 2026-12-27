using Reeve.Adapters.Zha.Contracts;

namespace Reeve.Adapters.Zha;

internal static class Attributes
{
    public static IReadOnlyDictionary<int, IReadOnlyDictionary<int, double?>> Traits { get; } = new Dictionary<int, IReadOnlyDictionary<int, double?>>
    {
        [ZhaClusters.WindowCovering] = Expected((0x0000, null)),
        [ZhaClusters.Thermostat] = Expected((0x001B, null)),
        [ZhaClusters.Color] = Expected((0x400A, null), (0x400B, null), (0x400C, null)),
        [ZhaClusters.Metering] = Expected((0x0300, 0), (0x0301, 1), (0x0302, 1)),
        [ZhaClusters.ElectricalMeasurement] = Expected((0x0600, 1), (0x0601, 1), (0x0602, 1), (0x0603, 1), (0x0604, 1), (0x0605, 1)),
    };

    public static IReadOnlyDictionary<int, IReadOnlyList<int>> State { get; } = new Dictionary<int, IReadOnlyList<int>>
    {
        [ZhaClusters.Power] = [0x0021],
        [ZhaClusters.OnOff] = [0x0000],
        [ZhaClusters.Level] = [0x0000],
        [ZhaClusters.DoorLock] = [0x0000],
        [ZhaClusters.WindowCovering] = [0x0008, 0x0009],
        [ZhaClusters.Thermostat] = [0x0000, 0x0011, 0x0012, 0x001C, 0x0029],
        [ZhaClusters.Color] = [0x0000, 0x0001, 0x0003, 0x0004, 0x0007, 0x0008],
        [ZhaClusters.Illuminance] = [0x0000],
        [ZhaClusters.Temperature] = [0x0000],
        [ZhaClusters.Pressure] = [0x0000],
        [ZhaClusters.Flow] = [0x0000],
        [ZhaClusters.Humidity] = [0x0000],
        [ZhaClusters.Occupancy] = [0x0000],
        [ZhaClusters.SoilMoisture] = [0x0000],
        [ZhaClusters.CarbonDioxide] = [0x0000],
        [ZhaClusters.Pm25] = [0x0000],
        [ZhaClusters.IasZone] = [0x0002],
        [ZhaClusters.Metering] = [0x0000, 0x0400],
        [ZhaClusters.ElectricalMeasurement] = [0x0505, 0x0508, 0x050B],
    };

    public static IReadOnlySet<int> ReadAfterCommand { get; } =
        new HashSet<int> { ZhaClusters.OnOff, ZhaClusters.Level, ZhaClusters.DoorLock, ZhaClusters.Thermostat, ZhaClusters.Color };

    private static Dictionary<int, double?> Expected(params (int Attribute, double? Default)[] attributes) =>
        attributes.ToDictionary(entry => entry.Attribute, entry => entry.Default);
}
