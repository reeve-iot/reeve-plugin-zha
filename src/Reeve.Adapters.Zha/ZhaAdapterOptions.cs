namespace Reeve.Adapters.Zha;

public sealed class ZhaAdapterOptions
{
    public string SerialPort { get; set; } = string.Empty;

    public string RadioExecutable { get; set; } = "/opt/zigbee-radio/zigbee-radio";

    public string DataDirectory { get; set; } = "/var/lib/zha";

    public int Channel { get; set; } = 15;

    public string NetworkKey { get; set; } = string.Empty;

    public string GatewayUrl { get; set; } = string.Empty;

    public string WorkloadToken { get; set; } = string.Empty;

    public string SpecHash { get; set; } = string.Empty;

    public string InstanceId { get; set; } = "default";

    public string AppVersion { get; set; } = "0.0.0-dev";

    public string? ApiSchema { get; set; }

    public string? ConfigurationError =>
        string.IsNullOrWhiteSpace(SerialPort) ? "No serial port is configured."
        : NetworkKey.Length != 32 || !NetworkKey.All(char.IsAsciiHexDigit) ? "The network key is not 32 hexadecimal characters."
        : Channel is < 11 or > 26 ? $"Zigbee channel {Channel} is not between 11 and 26."
        : null;
}
