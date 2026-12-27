using AwesomeAssertions;
using Xunit;

namespace Reeve.Adapters.Zha.Tests;

public sealed class AdapterOptionsTests
{
    private const string Key = "00112233445566778899aabbccddeeff";

    [Theory]
    [InlineData("", "")]
    [InlineData("/dev/ttyUSB0", "coordinator.example:6638")]
    [InlineData("", "coordinator.example")]
    [InlineData("", "tcp://coordinator.example:6638")]
    [InlineData("", "coordinator.example:0")]
    [InlineData("", ":6638")]
    public void A_coordinator_that_is_not_named_clearly_is_refused(string serialPort, string address) =>
        new ZhaAdapterOptions { SerialPort = serialPort, NetworkAddress = address, NetworkKey = Key }.ConfigurationError.Should().Contain("address");

    [Theory]
    [InlineData("/dev/ttyUSB0", "", "/dev/ttyUSB0")]
    [InlineData("", "coordinator.example:6638", "tcp://coordinator.example:6638")]
    [InlineData("", "192.0.2.10:6638", "tcp://192.0.2.10:6638")]
    public void The_radio_opens_the_configured_coordinator(string serialPort, string address, string expected)
    {
        var options = new ZhaAdapterOptions { SerialPort = serialPort, NetworkAddress = address, NetworkKey = Key };

        options.ConfigurationError.Should().BeNull();
        RadioProcessFactory.BuildStartInfo(options).ArgumentList[0].Should().Be(expected);
    }
}
