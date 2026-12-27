using AwesomeAssertions;
using Xunit;

namespace Reeve.Adapters.Zha.Tests;

public sealed class RadioProcessTests
{
    [Fact]
    public void The_radio_gets_the_key_by_environment_only_and_no_workload_token()
    {
        const string key = "00112233445566778899aabbccddeeff";
        Environment.SetEnvironmentVariable("REEVE_WORKLOAD_TOKEN", "token");
        Environment.SetEnvironmentVariable("Zha__NetworkKey", key);
        try
        {
            var start = RadioProcessFactory.BuildStartInfo(new ZhaAdapterOptions { SerialPort = "/dev/ttyACM0", NetworkKey = key, Channel = 20 });

            start.ArgumentList.Should().Equal("/dev/ttyACM0", "/var/lib/zha", "20");
            start.Environment.Where(variable => variable.Value == key).Select(variable => variable.Key).Should().Equal("ZIGBEE_NETWORK_KEY");
            start.Environment.Should().NotContainKey("REEVE_WORKLOAD_TOKEN");
        }
        finally
        {
            Environment.SetEnvironmentVariable("REEVE_WORKLOAD_TOKEN", null);
            Environment.SetEnvironmentVariable("Zha__NetworkKey", null);
        }
    }
}
