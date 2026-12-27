using System.Globalization;

namespace Reeve.Adapters.Zha;

public sealed class ZhaAdapterOptions
{
    public string SerialPort { get; set; } = string.Empty;

    public string NetworkAddress { get; set; } = string.Empty;

    public string RadioExecutable { get; set; } = "/opt/zigbee-radio/zigbee-radio";

    public string DataDirectory { get; set; } = "/var/lib/zha";

    public int Channel { get; set; } = 15;

    public string TimeZone { get; set; } = "Etc/UTC";

    public string NetworkKey { get; set; } = string.Empty;

    public string GatewayUrl { get; set; } = string.Empty;

    public string WorkloadToken { get; set; } = string.Empty;

    public string SpecHash { get; set; } = string.Empty;

    public string InstanceId { get; set; } = "default";

    public string AppVersion { get; set; } = "0.0.0-dev";

    public string? ApiSchema { get; set; }

    public string? ConfigurationError =>
        string.IsNullOrWhiteSpace(SerialPort) && string.IsNullOrWhiteSpace(NetworkAddress) ? "Neither a serial port nor a network address is configured."
        : !string.IsNullOrWhiteSpace(SerialPort) && !string.IsNullOrWhiteSpace(NetworkAddress) ? "Both a serial port and a network address are configured. Keep the one the coordinator uses."
        : !string.IsNullOrWhiteSpace(NetworkAddress) && !IsHostAndPort(NetworkAddress) ? $"The network address {NetworkAddress} is not a host and a port, such as coordinator.example:6638."
        : NetworkKey.Length != 32 || !NetworkKey.All(char.IsAsciiHexDigit) ? "The network key is not 32 hexadecimal characters."
        : Channel is < 11 or > 26 ? $"Zigbee channel {Channel} is not between 11 and 26."
        : !TimeZoneInfo.TryFindSystemTimeZoneById(TimeZone, out _) ? $"The time zone {TimeZone} is unknown. Enter a name such as Europe/Berlin."
        : null;

    internal string Coordinator => string.IsNullOrWhiteSpace(NetworkAddress) ? SerialPort.Trim() : $"tcp://{NetworkAddress.Trim()}";

    private static bool IsHostAndPort(string address)
    {
        var separator = address.LastIndexOf(':');
        return separator > 0
            && Uri.CheckHostName(address[..separator].Trim()) is not UriHostNameType.Unknown
            && ushort.TryParse(address[(separator + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var port)
            && port > 0;
    }
}
