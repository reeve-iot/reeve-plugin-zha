using System.Diagnostics;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Reeve.Adapters.Zha.TestSupport;
using Xunit;

namespace Reeve.Adapters.Zha.Tests;

public sealed class RadioProcessTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_new_network_is_ordered_only_when_asked_for(bool newNetwork)
    {
        var start = RadioProcessFactory.BuildStartInfo(new ZhaAdapterOptions { SerialPort = "/dev/ttyACM0", Channel = 20 }, newNetwork);

        start.ArgumentList.Should().Equal(["/dev/ttyACM0", "/var/lib/zha", "20", .. newNetwork ? (string[])["new-network"] : []]);
    }

    [Fact]
    public async Task A_line_on_the_error_output_is_logged_at_the_level_it_names()
    {
        var logger = new RecordingLogger();
        var shell = new ProcessStartInfo("/bin/sh", ["-c", "printf 'ERROR one\\n  WARN two\\nthree\\n' >&2"])
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };

        await using (var process = new RadioProcess(shell, logger))
        {
            await process.Lines.Completion;
        }

        logger.Entries.Should().Equal(
            (LogLevel.Error, "zigbee-radio: ERROR one"),
            (LogLevel.Warning, "zigbee-radio: WARN two"),
            (LogLevel.Information, "zigbee-radio: three"));
    }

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
