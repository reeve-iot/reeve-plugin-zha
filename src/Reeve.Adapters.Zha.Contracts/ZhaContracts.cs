using System.Globalization;

namespace Reeve.Adapters.Zha.Contracts;

public static class ZhaAdapterType
{
    public const string Value = "zha";
}

public sealed record ZhaEndpoint(int Id, int Profile, int DeviceId, IReadOnlyList<int> Inputs, IReadOnlyList<int> Outputs);

public sealed record ZhaDevice(
    string Ieee,
    string? Manufacturer,
    string? Model,
    bool Sleepy,
    int? ZoneType,
    IReadOnlyList<ZhaEndpoint> Endpoints,
    IReadOnlyDictionary<string, double> Traits);

public static class ZhaAttributeKey
{
    public static string Of(int endpoint, int cluster, int attribute) =>
        string.Create(CultureInfo.InvariantCulture, $"{endpoint}/{cluster:x4}/{attribute:x4}");

    public static string OfByte(int endpoint, int cluster, int attribute, int position) =>
        string.Create(CultureInfo.InvariantCulture, $"{Of(endpoint, cluster, attribute)}/{position:x2}");
}

public static class ZhaClusters
{
    public const int Basic = 0x0000;
    public const int Power = 0x0001;
    public const int Scenes = 0x0005;
    public const int OnOff = 0x0006;
    public const int Level = 0x0008;
    public const int DoorLock = 0x0101;
    public const int WindowCovering = 0x0102;
    public const int Thermostat = 0x0201;
    public const int Color = 0x0300;
    public const int Illuminance = 0x0400;
    public const int Temperature = 0x0402;
    public const int Pressure = 0x0403;
    public const int Flow = 0x0404;
    public const int Humidity = 0x0405;
    public const int Occupancy = 0x0406;
    public const int SoilMoisture = 0x0408;
    public const int CarbonDioxide = 0x040D;
    public const int Pm25 = 0x042A;
    public const int IasZone = 0x0500;
    public const int Metering = 0x0702;
    public const int ElectricalMeasurement = 0x0B04;
    public const int Tuya = 0xEF00;
}

public static class ZhaTelemetryKeys
{
    public const string Readings = "readings";

    public const string Reachable = "reachable";

    public const string Removed = "removed";

    public const string Event = "event";

    public const string CoordinatorReady = "coordinatorReady";

    public const string CoordinatorError = "coordinatorError";

    public const string CoordinatorProblem = "coordinatorProblem";

    public const string KnownDevices = "knownDevices";
}

public static class ZhaMetadataKeys
{
    public const string Device = "device";
}

public static class ZhaExternalIds
{
    public const string CoordinatorSuffix = "coordinator";

    public static string Of(string adapterInstanceId, string ieee) => $"{adapterInstanceId}:{ieee}";
}

public sealed record ZhaRemoteEvent(int Endpoint, int Cluster, int Command, IReadOnlyDictionary<string, double> Fields);

public static class ZhaCommandKinds
{
    public const string Device = "zha.device";

    public const string Control = "zha.control";
}

public sealed record ZhaStep(int Endpoint, int Cluster, string? Command, int? Attribute, IReadOnlyList<double> Values, int? DataType = null);

public sealed record ZhaDeviceCommand(string Ieee, IReadOnlyList<ZhaStep> Steps);

public static class ZhaControlActions
{
    public const string StartPairing = "start_pairing";

    public const string PairingStatus = "pairing_status";

    public const string StopPairing = "stop_pairing";

    public const string Remove = "remove";

    public const string Interview = "interview";

    public const string NewNetwork = "new_network";
}

public sealed record ZhaControl(
    string Action,
    string? FlowId = null,
    int? Seconds = null,
    string? Ieee = null,
    string? InstallCode = null,
    bool? Force = null);

public static class ZhaCoordinatorProblems
{
    public const string Storage = "storage";

    public const string NetworkLost = "network_lost";

    public const string NetworkKey = "network_key";

    public const string ForeignNetwork = "foreign_network";

    public const string FrameCounter = "frame_counter";

    public const string ChangedKey = "changed_key";
}

public static class ZhaPairingPhases
{
    public const string Idle = "idle";

    public const string Waiting = "waiting";

    public const string Interviewing = "interviewing";

    public const string Paired = "paired";

    public const string Failed = "failed";
}

public sealed record ZhaPairingStatus(string Phase, string? Ieee = null, string? Name = null, string? Message = null);

public static class ZhaErrorCodes
{
    public const string CoordinatorUnavailable = "coordinator_unavailable";

    public const string UnknownDevice = "unknown_device";

    public const string DeviceRefused = "device_refused";

    public const string DeviceTimeout = "device_timeout";

    public const string InvalidRequest = "invalid_request";

    public const string PairingRunning = "pairing_running";

    public const string ForeignPairing = "foreign_pairing";
}
