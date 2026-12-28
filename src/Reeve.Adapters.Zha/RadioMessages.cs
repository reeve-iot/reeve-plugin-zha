using System.Text.Json;
using System.Text.Json.Serialization;
using Reeve.Adapters.Zha.Contracts;

namespace Reeve.Adapters.Zha;

internal sealed record RadioRequest(
    long Id,
    string Op,
    string? Ieee = null,
    int? Endpoint = null,
    int? Cluster = null,
    string? Name = null,
    IReadOnlyList<double>? Values = null,
    int? Attribute = null,
    double? Value = null,
    IReadOnlyList<int>? Attributes = null,
    int? Seconds = null,
    string? Code = null,
    bool? Force = null,
    int? Command = null,
    string? Payload = null,
    double? Within = null);

internal sealed record RadioFailure(string Code, string Message);

internal sealed record RadioDescription(
    string Ieee, string? Manufacturer, string? Model, bool Sleepy, int? ZoneType, IReadOnlyList<ZhaEndpoint> Endpoints);

[JsonPolymorphic(TypeDiscriminatorPropertyName = "event", IgnoreUnrecognizedTypeDiscriminators = true)]
[JsonDerivedType(typeof(RadioStarted), "started")]
[JsonDerivedType(typeof(RadioFailed), "failed")]
[JsonDerivedType(typeof(RadioPermit), "permit")]
[JsonDerivedType(typeof(RadioJoined), "joined")]
[JsonDerivedType(typeof(RadioLeft), "left")]
[JsonDerivedType(typeof(RadioRemoved), "removed")]
[JsonDerivedType(typeof(RadioNotice), "notice")]
[JsonDerivedType(typeof(RadioInterviewFailed), "interviewFailed")]
[JsonDerivedType(typeof(RadioDevice), "device")]
[JsonDerivedType(typeof(RadioAttributes), "attributes")]
[JsonDerivedType(typeof(RadioCommand), "command")]
[JsonDerivedType(typeof(RadioFrame), "frame")]
[JsonDerivedType(typeof(RadioSeen), "seen")]
[JsonDerivedType(typeof(RadioResponse), "response")]
internal record RadioEvent;

internal sealed record RadioStarted(string Coordinator, string Kind, string Firmware, int Channel, bool Formed, int Devices = 0) : RadioEvent;

internal sealed record RadioFailed(string Message, string? Code = null) : RadioEvent;

internal sealed record RadioPermit(int Seconds) : RadioEvent;

internal sealed record RadioJoined(string Ieee, bool? Rejoin = null) : RadioEvent;

internal sealed record RadioLeft(string Ieee) : RadioEvent;

internal sealed record RadioRemoved(string Ieee) : RadioEvent;

internal sealed record RadioNotice(string? Code = null, string? Message = null) : RadioEvent;

internal sealed record RadioInterviewFailed(string Ieee, string Message) : RadioEvent;

internal sealed record RadioDevice(RadioDescription Device, bool Interviewed) : RadioEvent;

internal sealed record RadioAttributes(string Ieee, int Endpoint, int Cluster, IReadOnlyDictionary<int, double?> Values) : RadioEvent;

internal sealed record RadioCommand(
    string Ieee, int Endpoint, int Cluster, int Command, IReadOnlyDictionary<string, double?> Fields, bool FromServer) : RadioEvent;

internal sealed record RadioFrame(string Ieee, int Endpoint, int Cluster, int Command, string Payload) : RadioEvent;

internal sealed record RadioSeen(string Ieee) : RadioEvent;

internal sealed record RadioResponse(long Id, RadioFailure? Error = null, IReadOnlyDictionary<int, double?>? Values = null) : RadioEvent;

[JsonSourceGenerationOptions(
    JsonSerializerDefaults.Web,
    GenerationMode = JsonSourceGenerationMode.Metadata,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    AllowOutOfOrderMetadataProperties = true)]
[JsonSerializable(typeof(RadioRequest))]
[JsonSerializable(typeof(RadioEvent))]
internal sealed partial class RadioJson : JsonSerializerContext;

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(ZhaDevice))]
[JsonSerializable(typeof(ZhaDeviceCommand))]
[JsonSerializable(typeof(ZhaControl))]
[JsonSerializable(typeof(ZhaPairingStatus))]
[JsonSerializable(typeof(ZhaRemoteEvent))]
[JsonSerializable(typeof(Dictionary<string, double>))]
[JsonSerializable(typeof(Dictionary<string, LearnedTraits>))]
internal sealed partial class ZhaAdapterJson : JsonSerializerContext;
