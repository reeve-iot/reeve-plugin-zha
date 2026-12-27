using System.Text.Json;
using System.Text.Json.Serialization;
using Reeve.Adapters.Protocol;
using Reeve.Adapters.Protocol.Session;
using Reeve.Adapters.Zha.Contracts;

namespace Reeve.Plugins.Zha;

internal sealed record ZhaObservedDevice(ZhaDevice Device, Dictionary<string, double> Readings);

internal sealed record ZhaCheckpoint(int Version, Dictionary<string, ZhaObservedDevice> Devices);

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(ZhaDevice))]
[JsonSerializable(typeof(ZhaDeviceCommand))]
[JsonSerializable(typeof(ZhaControl))]
[JsonSerializable(typeof(ZhaPairingStatus))]
[JsonSerializable(typeof(ZhaRemoteEvent))]
[JsonSerializable(typeof(ZhaCheckpoint))]
[JsonSerializable(typeof(Dictionary<string, double>))]
[JsonSerializable(typeof(DiscoveredDeviceMessage))]
[JsonSerializable(typeof(DeviceStateMessage))]
[JsonSerializable(typeof(SnapshotPayload))]
internal sealed partial class ZhaPluginJson : JsonSerializerContext;
