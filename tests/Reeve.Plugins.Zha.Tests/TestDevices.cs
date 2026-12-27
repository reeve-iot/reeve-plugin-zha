using Reeve.Adapters.Zha.Contracts;

namespace Reeve.Plugins.Zha.Tests;

internal static class TestDevices
{
    public const string Ieee = "00158d00000000aa";

    public static ZhaEndpoint Endpoint(int id, int deviceId, int[] inputs, int[]? outputs = null, int profile = 0x0104) => new(id, profile, deviceId, inputs, outputs ?? []);

    public static ZhaDevice Device(params ZhaEndpoint[] endpoints) => new(Ieee, "Maker", "Model", false, null, endpoints, new Dictionary<string, double>());

    public static ZhaDevice With(this ZhaDevice device, params (string Key, double Value)[] traits) =>
        device with { Traits = traits.ToDictionary(trait => trait.Key, trait => trait.Value) };

    public static Dictionary<string, double> Readings(params (string Key, double Value)[] readings) => readings.ToDictionary(reading => reading.Key, reading => reading.Value);

    public static ZhaDeviceProfile Profile(this ZhaDevice device) => ZhaDeviceProfile.Of(device, $"default:{device.Ieee}");

    public static TState Read<TState>(this ZhaDevice device, params (string Key, double Value)[] readings) where TState : class =>
        (device.Profile().Read(Readings(readings), true, null).State as TState)!;
}
