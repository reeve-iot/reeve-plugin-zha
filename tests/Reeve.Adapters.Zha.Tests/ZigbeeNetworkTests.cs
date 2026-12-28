using System.Collections.Concurrent;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Adapters.Protocol;
using Reeve.Adapters.Zha.Contracts;
using Reeve.Adapters.Zha.TestSupport;
using Xunit;

namespace Reeve.Adapters.Zha.Tests;

public sealed class ZigbeeNetworkTests : IDisposable
{
    private const string Lamp = "0000000000000001";
    private const string Sensor = "0000000000000002";
    private const string Meter = "0000000000000003";

    private static readonly TimeSpan OneMinute = TimeSpan.FromMinutes(1);

    private readonly DirectoryInfo _data = Directory.CreateTempSubdirectory("zha-tests-");
    private readonly CountingTime _time;
    private readonly ZhaAdapterOptions _options = new() { InstanceId = "home" };
    private readonly ChangeSignal _changed = new();
    private readonly FakeRadio _radio;
    private readonly RecordingPublisher _published;
    private readonly ZigbeeNetwork _network;

    public ZigbeeNetworkTests()
    {
        _time = new CountingTime(_changed.Raise);
        _radio = new FakeRadio(_changed.Raise);
        _published = new RecordingPublisher(_changed.Raise);
        _network = Build();
    }

    private ZigbeeNetwork Build(ILogger<ZigbeeNetwork>? logger = null)
    {
        _options.DataDirectory = _data.FullName;
        var network = new ZigbeeNetwork(_options, _radio, new TraitStore(_options, NullLogger<TraitStore>.Instance), logger ?? NullLogger<ZigbeeNetwork>.Instance, _time)
        {
            Publisher = _published,
        };
        _radio.Received = network.Receive;
        return network;
    }

    public void Dispose()
    {
        _network.Dispose();
        _data.Delete(recursive: true);
    }

    private static RadioDevice Device(string ieee, bool sleepy, bool interviewed, params int[] inputs) => new(
        new RadioDescription(ieee, "Maker", "Model", sleepy, null, [new ZhaEndpoint(1, 0x0104, 0x0100, [0x0000, .. inputs], [])]), interviewed);

    private Task ReachableAsync(string ieee, bool expected) =>
        _changed.UntilAsync(() => _published.Flag(ieee, ZhaTelemetryKeys.Reachable) == expected, $"{ieee} to be {(expected ? "reachable" : "unreachable")}");

    [Fact]
    public async Task A_mains_device_that_fell_silent_is_asked_and_counts_as_offline_only_when_it_does_not_answer()
    {
        _network.Receive(Device(Lamp, sleepy: false, interviewed: false, ZhaClusters.OnOff));
        await _network.BackgroundWorkAsync();

        _time.Advance(ZigbeeNetwork.MainsSilence + OneMinute);
        _network.CheckSilentDevices();
        await _network.BackgroundWorkAsync();
        _radio.Reads(Lamp, ZhaClusters.Basic).Should().Be(1);
        _published.Flag(Lamp, ZhaTelemetryKeys.Reachable).Should().BeTrue();

        _radio.Silent.TryAdd(Lamp, 0);
        _time.Advance(ZigbeeNetwork.MainsSilence + OneMinute);
        _network.CheckSilentDevices();
        await ReachableAsync(Lamp, false);

        _network.Receive(new RadioAttributes(Lamp, 1, ZhaClusters.OnOff, new Dictionary<int, double?> { [0] = 1 }));
        await ReachableAsync(Lamp, true);
    }

    [Fact]
    public async Task A_silent_device_is_not_asked_again_before_the_pause_has_passed()
    {
        _network.Receive(Device(Lamp, sleepy: false, interviewed: false, ZhaClusters.OnOff));
        await _network.BackgroundWorkAsync();
        _radio.Silent.TryAdd(Lamp, 0);
        _time.Advance(ZigbeeNetwork.MainsSilence + OneMinute);

        _network.CheckSilentDevices();
        await _network.BackgroundWorkAsync();
        _published.Flag(Lamp, ZhaTelemetryKeys.Reachable).Should().BeFalse();
        _network.CheckSilentDevices();
        _time.Advance(OneMinute);
        _network.CheckSilentDevices();
        await _network.BackgroundWorkAsync();

        _radio.Reads(Lamp, ZhaClusters.Basic).Should().Be(1);
    }

    [Fact]
    public async Task A_sleepy_device_is_never_asked_and_its_state_is_not_claimed_until_it_speaks()
    {
        _network.Receive(Device(Sensor, sleepy: true, interviewed: false, ZhaClusters.Temperature));
        _published.Flag(Sensor, ZhaTelemetryKeys.Reachable).Should().BeNull();
        _network.BuildSnapshot().States.Should().NotContain(state => state.ExternalId == $"home:{Sensor}");

        _network.Receive(new RadioAttributes(Sensor, 1, ZhaClusters.Temperature, new Dictionary<int, double?> { [0] = 2100 }));
        await ReachableAsync(Sensor, true);
        _time.Advance(ZigbeeNetwork.SleepySilence);
        _network.CheckSilentDevices();
        _published.Flag(Sensor, ZhaTelemetryKeys.Reachable).Should().BeTrue();
        _time.Advance(OneMinute);
        _network.CheckSilentDevices();

        await ReachableAsync(Sensor, false);
        _radio.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task A_scale_the_device_did_not_give_is_asked_for_again_later_and_then_kept_over_a_restart()
    {
        _radio.Silent.TryAdd(Meter, 0);
        _network.Receive(Device(Meter, sleepy: false, interviewed: true, ZhaClusters.Metering));
        await _network.BackgroundWorkAsync();
        _published.Device(Meter).Traits.Should().BeEmpty();

        _radio.Silent.Clear();
        _radio.Answers[(Meter, ZhaClusters.Metering)] = new Dictionary<int, double?> { [0x0301] = 1, [0x0302] = 3600 };
        var asked = _radio.Reads(Meter, ZhaClusters.Metering);
        _network.Receive(new RadioSeen(Meter));
        await _network.BackgroundWorkAsync();
        _radio.Reads(Meter, ZhaClusters.Metering).Should().Be(asked, "the pause has not passed");
        _time.Advance(ZigbeeNetwork.RetryPause + OneMinute);
        _network.Receive(new RadioSeen(Meter));

        await _changed.UntilAsync(() => _published.Device(Meter).Traits.GetValueOrDefault("1/0702/0302") == 3600, "the scale");
        _published.Device(Meter).Traits["1/0702/0300"].Should().Be(0, "a meter that names no unit counts kilowatt-hours");

        using var restarted = Build();
        restarted.Receive(Device(Meter, sleepy: true, interviewed: false, ZhaClusters.Metering));
        _published.Device(Meter).Traits.Should().ContainKey("1/0702/0302");
    }

    [Fact]
    public async Task Commands_of_one_device_keep_their_order_and_do_not_hold_up_another()
    {
        _network.Receive(Device(Lamp, sleepy: false, interviewed: false, ZhaClusters.OnOff));
        _network.Receive(Device(Meter, sleepy: false, interviewed: false, ZhaClusters.OnOff));
        await ReachableAsync(Lamp, true);
        await ReachableAsync(Meter, true);
        var held = new TaskCompletionSource();
        _radio.Held[Lamp] = held.Task;

        var first = _network.SendAsync(OnOff(Lamp, "on"), CancellationToken.None);
        var second = _network.SendAsync(OnOff(Lamp, "off"), CancellationToken.None);
        (await _network.SendAsync(OnOff(Meter, "on"), CancellationToken.None)).ErrorCode.Should().BeNull();
        _radio.Commands(Lamp).Should().Equal("on");
        held.SetResult();
        await first;
        await second;

        _radio.Commands(Lamp).Should().Equal("on", "off");
    }

    [Fact]
    public async Task A_failed_step_stops_the_steps_after_it()
    {
        _network.Receive(Device(Lamp, sleepy: false, interviewed: false, ZhaClusters.OnOff, ZhaClusters.Level));
        await ReachableAsync(Lamp, true);
        _radio.Refused.TryAdd(Lamp, 0);

        var outcome = await _network.SendAsync(new ZhaDeviceCommand(Lamp,
            [new ZhaStep(1, ZhaClusters.OnOff, "on", null, []), new ZhaStep(1, ZhaClusters.Level, "move_to_level", null, [10, 0])]), CancellationToken.None);

        outcome.ErrorCode.Should().Be(ZhaErrorCodes.DeviceRefused);
        _radio.Commands(Lamp).Should().Equal("on");
    }

    [Fact]
    public async Task Pairing_that_nobody_joins_ends_when_the_network_closes_and_not_by_an_older_close()
    {
        await _network.ControlAsync(new ZhaControl(ZhaControlActions.StartPairing, "flow", 60), CancellationToken.None);
        _network.Receive(new RadioPermit(0));
        _network.Pairing.StatusFor("flow")!.Phase.Should().Be(ZhaPairingPhases.Waiting);

        _network.Receive(new RadioPermit(60));
        _network.Receive(new RadioPermit(0));

        _network.Pairing.StatusFor("flow")!.Phase.Should().Be(ZhaPairingPhases.Failed);
        _network.Pairing.StatusFor("another").Should().BeNull();
    }

    [Fact]
    public async Task Pairing_with_a_device_that_joins_but_does_not_answer_ends_with_its_reason()
    {
        await _network.ControlAsync(new ZhaControl(ZhaControlActions.StartPairing, "flow", 60), CancellationToken.None);
        _network.Receive(new RadioJoined(Sensor));
        _network.Receive(new RadioInterviewFailed(Sensor, "no response"));
        _network.Pairing.StatusFor("flow")!.Phase.Should().Be(ZhaPairingPhases.Interviewing);

        _time.Advance(Pairing.InterviewTime + OneMinute);

        _network.Pairing.StatusFor("flow").Should().Match<ZhaPairingStatus>(status =>
            status.Phase == ZhaPairingPhases.Failed && status.Message!.Contains("no response") && status.Message.Contains(Sensor));
        (await _network.ControlAsync(new ZhaControl(ZhaControlActions.StartPairing, "next", 60), CancellationToken.None)).ErrorCode.Should().BeNull();
    }

    [Fact]
    public async Task A_device_that_leaves_by_itself_is_not_reported_as_removed_on_request()
    {
        _network.Receive(Device(Lamp, sleepy: false, interviewed: false, ZhaClusters.OnOff));
        await _network.BackgroundWorkAsync();
        _network.Receive(new RadioLeft(Lamp));
        _published.Flag(Lamp, ZhaTelemetryKeys.Reachable).Should().BeFalse();
        _published.Flag(Lamp, ZhaTelemetryKeys.Removed).Should().BeNull("it may still be there");

        await _network.ControlAsync(new ZhaControl(ZhaControlActions.Remove, Ieee: Lamp), CancellationToken.None);
        _published.Flag(Lamp, ZhaTelemetryKeys.Removed).Should().BeTrue();
        _network.BuildSnapshot().Devices.Should().BeEmpty();
    }

    private static ZhaDeviceCommand OnOff(string ieee, string name) => new(ieee, [new ZhaStep(1, ZhaClusters.OnOff, name, null, [])]);

    private sealed class RecordingPublisher(Action changed) : IReevePublisher
    {
        private readonly ConcurrentQueue<DeviceStateMessage> _states = new();
        private readonly ConcurrentQueue<DiscoveredDeviceMessage> _devices = new();

        public ConcurrentQueue<(string Ieee, bool Described)> Order { get; } = new();

        public void Publish(DiscoveredDeviceMessage device)
        {
            _devices.Enqueue(device);
            Order.Enqueue((device.ExternalId.Split(':')[^1], true));
            changed();
        }

        public void Publish(DeviceStateMessage state)
        {
            _states.Enqueue(state);
            Order.Enqueue((state.ExternalId.Split(':')[^1], false));
            changed();
        }

        public bool? Flag(string ieee, string key) => _states.LastOrDefault(state => state.ExternalId == $"home:{ieee}" && state.Telemetry.ContainsKey(key))?.Telemetry[key] as bool?;

        public ZhaDevice Device(string ieee) => System.Text.Json.JsonSerializer.Deserialize(
            (string)_devices.Last(device => device.ExternalId == $"home:{ieee}").Metadata![ZhaMetadataKeys.Device], ZhaAdapterJson.Default.ZhaDevice)!;
    }

    [Fact]
    public async Task A_whole_command_ends_before_the_plugin_stops_waiting_and_sends_no_later_step()
    {
        _network.Receive(Device(Lamp, sleepy: false, interviewed: false, ZhaClusters.OnOff, ZhaClusters.Level));
        await _network.BackgroundWorkAsync();
        _radio.Held[Lamp] = new TaskCompletionSource().Task;

        var command = _network.SendAsync(new ZhaDeviceCommand(Lamp,
            [new ZhaStep(1, ZhaClusters.OnOff, "on", null, []), new ZhaStep(1, ZhaClusters.Level, "move_to_level", null, [10, 0])]), CancellationToken.None);
        await _changed.UntilAsync(() => _radio.Commands(Lamp).Count == 1, "the first step");
        _time.Advance(ZigbeeNetwork.CommandTime);

        (await command).ErrorCode.Should().Be(ZhaErrorCodes.DeviceTimeout);
        _radio.Commands(Lamp).Should().Equal("on");
        _radio.Requests.Last(request => request.Op == "command").Within.Should().Be(ZigbeeNetwork.CommandTime.TotalSeconds);
    }

    [Fact]
    public async Task A_device_is_described_before_it_counts_as_reachable_again()
    {
        _network.Receive(Device(Sensor, sleepy: true, interviewed: true, ZhaClusters.Temperature));
        await _network.BackgroundWorkAsync();

        _published.Order.First(entry => entry.Ieee == Sensor).Described.Should().BeTrue();
    }

    [Fact]
    public async Task A_pairing_that_cannot_open_the_network_closes_it()
    {
        _radio.RefusesToOpen = true;

        (await _network.ControlAsync(new ZhaControl(ZhaControlActions.StartPairing, "flow", 60), CancellationToken.None)).ErrorCode.Should().NotBeNull();

        _radio.Requests.Where(request => request.Op == "permit").Select(request => request.Seconds).Should().Equal(60, 0);
        _network.Pairing.StatusFor("flow").Should().BeNull();
    }

    [Fact]
    public async Task A_pairing_refused_while_the_adapter_stops_asks_the_radio_nothing_more()
    {
        _radio.RefusesToOpen = true;
        _network.Stop();

        (await _network.ControlAsync(new ZhaControl(ZhaControlActions.StartPairing, "flow", 60), CancellationToken.None)).ErrorCode.Should().NotBeNull();

        _radio.Requests.Where(request => request.Op == "permit").Select(request => request.Seconds).Should().Equal(60);
    }

    [Theory]
    [InlineData(true, ZhaPairingPhases.Failed)]
    [InlineData(false, ZhaPairingPhases.Paired)]
    [InlineData(null, ZhaPairingPhases.Paired)]
    public async Task A_known_device_ends_a_pairing_only_if_it_did_not_merely_come_back(bool? rejoin, string expected)
    {
        _network.Receive(Device(Lamp, sleepy: false, interviewed: false, ZhaClusters.OnOff));
        await _network.ControlAsync(new ZhaControl(ZhaControlActions.StartPairing, "flow", 60), CancellationToken.None);
        _network.Receive(new RadioPermit(60));

        _network.Receive(new RadioJoined(Lamp, rejoin));
        _network.Receive(Device(Lamp, sleepy: false, interviewed: true, ZhaClusters.OnOff));
        await _network.BackgroundWorkAsync();
        _network.Receive(new RadioPermit(0));

        _network.Pairing.StatusFor("flow")!.Phase.Should().Be(expected);
    }

    [Fact]
    public async Task A_report_that_follows_an_answer_is_not_overwritten_by_that_answer()
    {
        _radio.Answers[(Lamp, ZhaClusters.OnOff)] = new Dictionary<int, double?> { [0] = 0 };
        _radio.Received = message =>
        {
            _network.Receive(message);
            if (message is RadioAttributes { Cluster: ZhaClusters.OnOff } answer)
                _network.Receive(answer with { Values = new Dictionary<int, double?> { [0] = 1 } });
        };

        _network.Receive(Device(Lamp, sleepy: false, interviewed: true, ZhaClusters.OnOff));
        await _network.BackgroundWorkAsync();

        _radio.Reads(Lamp, ZhaClusters.OnOff).Should().Be(1);
        _network.BuildSnapshot().States.Single(state => state.Telemetry.ContainsKey(ZhaTelemetryKeys.Readings))
            .Telemetry[ZhaTelemetryKeys.Readings]!.ToString().Should().Contain("\"1/0006/0000\":1");
    }

    [Fact]
    public async Task On_a_coordinator_that_cannot_tell_rejoins_a_device_that_was_gone_ends_the_pairing_at_once()
    {
        _network.Receive(Device(Lamp, sleepy: false, interviewed: false, ZhaClusters.OnOff));
        _network.Receive(new RadioLeft(Lamp));
        await _network.ControlAsync(new ZhaControl(ZhaControlActions.StartPairing, "flow", 60), CancellationToken.None);
        _network.Receive(new RadioPermit(60));

        _network.Receive(new RadioJoined(Lamp, null));
        _network.Receive(Device(Lamp, sleepy: false, interviewed: true, ZhaClusters.OnOff));
        await _network.BackgroundWorkAsync();

        _network.Pairing.StatusFor("flow")!.Phase.Should().Be(ZhaPairingPhases.Paired);
    }

    [Fact]
    public async Task A_device_that_was_merely_offline_does_not_end_a_pairing_at_once()
    {
        _network.Receive(Device(Lamp, sleepy: false, interviewed: false, ZhaClusters.OnOff));
        await _network.BackgroundWorkAsync();
        _radio.Silent.TryAdd(Lamp, 0);
        _time.Advance(ZigbeeNetwork.MainsSilence + OneMinute);
        _network.CheckSilentDevices();
        await ReachableAsync(Lamp, false);
        _radio.Silent.Clear();
        await _network.ControlAsync(new ZhaControl(ZhaControlActions.StartPairing, "flow", 60), CancellationToken.None);
        _network.Receive(new RadioPermit(60));

        _network.Receive(new RadioJoined(Lamp, null));

        _network.Pairing.StatusFor("flow")!.Phase.Should().Be(ZhaPairingPhases.Waiting);
    }

    [Theory]
    [InlineData(null, false, null)]
    [InlineData(null, true, null)]
    [InlineData("unknown_device", false, ZhaErrorCodes.UnknownDevice)]
    [InlineData("unknown_device", true, null)]
    [InlineData("coordinator", true, ZhaErrorCodes.CoordinatorUnavailable)]
    public async Task The_radio_decides_whether_a_device_the_adapter_does_not_know_is_removed(string? answer, bool force, string? expected)
    {
        _radio.RemovalError = answer;

        var outcome = await _network.ControlAsync(new ZhaControl(ZhaControlActions.Remove, Ieee: Lamp, Force: force), CancellationToken.None);

        outcome.ErrorCode.Should().Be(expected);
        _radio.Requests.Should().ContainSingle(request => request.Op == "remove" && request.Force == force);
        (_published.Flag(Lamp, ZhaTelemetryKeys.Removed) == true).Should().Be(expected is null);
    }

    [Fact]
    public async Task A_removed_device_leaves_no_traits_behind()
    {
        _radio.Answers[(Meter, ZhaClusters.Metering)] = new Dictionary<int, double?> { [0x0301] = 1, [0x0302] = 3600 };
        _network.Receive(Device(Meter, sleepy: false, interviewed: true, ZhaClusters.Metering));
        await _network.BackgroundWorkAsync();
        var traits = Path.Combine(_data.FullName, "traits.json");
        (await File.ReadAllTextAsync(traits)).Should().Contain(Meter);

        _network.Receive(new RadioRemoved(Meter));

        (await File.ReadAllTextAsync(traits)).Should().NotContain(Meter);
    }

    [Theory]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("{\"0000000000000003\":null}")]
    [InlineData("{\"0000000000000003\":{}}")]
    public async Task Traits_that_cannot_be_read_are_asked_for_again(string stored)
    {
        await File.WriteAllTextAsync(Path.Combine(_data.FullName, "traits.json"), stored);
        _radio.Answers[(Meter, ZhaClusters.Metering)] = new Dictionary<int, double?> { [0x0301] = 1, [0x0302] = 1000 };
        using var stopping = new CancellationTokenSource();
        using var network = Build();

        network.Receive(Device(Meter, sleepy: false, interviewed: false, ZhaClusters.Metering));
        await network.BackgroundWorkAsync();

        _published.Device(Meter).Traits["1/0702/0302"].Should().Be(1000);
    }

    [Fact]
    public async Task A_disposed_network_ends_its_work_and_starts_none()
    {
        _radio.HeldReads[Lamp] = new TaskCompletionSource().Task;
        _network.Receive(Device(Lamp, sleepy: false, interviewed: false, ZhaClusters.OnOff));
        await _changed.UntilAsync(() => _radio.Requests.Any(request => request.Ieee == Lamp), "the lamp to be read");
        _network.BackgroundWorkAsync().IsCompleted.Should().BeFalse();

        _network.Dispose();
        _network.BackgroundWorkAsync().IsCompleted.Should().BeTrue();
        _network.Stop();
        var asked = _radio.Requests.Length;
        _network.Receive(Device(Meter, sleepy: false, interviewed: false, ZhaClusters.OnOff));

        _network.BackgroundWorkAsync().IsCompleted.Should().BeTrue();
        _radio.Requests.Should().HaveCount(asked);
    }

    [Fact]
    public async Task A_snapshot_names_the_known_devices_only_when_all_have_been_read()
    {
        _network.Receive(new RadioStarted("c", "ezsp", "8", 15, false, Devices: 2));
        _network.Receive(Device(Lamp, sleepy: false, interviewed: false, ZhaClusters.OnOff));
        KnownDevices().Should().BeNull();

        _network.Receive(Device(Sensor, sleepy: true, interviewed: false, ZhaClusters.Temperature));
        await _network.BackgroundWorkAsync();

        KnownDevices()!.Split(' ').Should().BeEquivalentTo(Lamp, Sensor);
    }

    private string? KnownDevices() => _network.BuildSnapshot().States
        .Select(state => state.Telemetry.TryGetValue(ZhaTelemetryKeys.KnownDevices, out var known) ? (string)known : null).FirstOrDefault(known => known is not null);

    private static RadioDevice Tuya(string manufacturer, bool sleepy = false) => new(
        new RadioDescription(Lamp, manufacturer, "TS0601", sleepy, null, [new ZhaEndpoint(1, 0x0104, 0x0051, [0x0000, ZhaClusters.Tuya], [])]), Interviewed: true);

    private static RadioFrame TuyaFrame(int command, string payload) => new(Lamp, 1, ZhaClusters.Tuya, command, payload);

    private static ZhaDeviceCommand SwitchOn(int dp) => new(Lamp, [new ZhaStep(1, ZhaClusters.Tuya, null, dp, [1], 1)]);

    private Task SentAsync(int command, string payload) =>
        _changed.UntilAsync(() => _radio.Sent(command).Contains(payload), $"command {command:x2} with {payload}");

    [Fact]
    public async Task A_tuya_command_is_done_when_the_device_reports_the_value_and_not_before()
    {
        _network.Receive(Tuya("_TZE200_aqnazj70"));
        var command = _network.SendAsync(SwitchOn(3), CancellationToken.None);
        await SentAsync(0x00, "0100030100" + "0101");

        _network.Receive(TuyaFrame(0x02, "0001" + "0201000101"));
        _network.Receive(TuyaFrame(0x02, "0002" + "0301000100"));
        command.IsCompleted.Should().BeFalse("neither report is the ordered value");
        _network.Receive(TuyaFrame(0x01, "0003" + "0301000101"));

        (await command).ErrorCode.Should().BeNull();
    }

    [Fact]
    public async Task A_tuya_device_that_does_not_report_the_value_fails_the_command_in_time()
    {
        _network.Receive(Tuya("_TZE200_aqnazj70"));
        var command = _network.SendAsync(SwitchOn(1), CancellationToken.None);
        await _changed.UntilAsync(() => _time.Timers == 2, "the wait for the confirmation");

        _time.Advance(ZigbeeNetwork.ConfirmationWait);

        (await command).ErrorCode.Should().Be(ZhaErrorCodes.DeviceTimeout);
    }

    [Theory]
    [InlineData("_TZE200_aqnazj70", false, false)]
    [InlineData("_TZE284_6ycgarab", false, true)]
    [InlineData("_TZE200_bvu2wnxz", true, false)]
    [InlineData("_TZE200_yjjdcqsq", true, true)]
    public async Task A_tuya_device_is_asked_for_its_datapoints_only_if_its_model_needs_the_question(string manufacturer, bool sleepy, bool asked)
    {
        _network.Receive(Tuya(manufacturer, sleepy));
        _network.Receive(TuyaFrame(0x25, "0007"));
        await _network.BackgroundWorkAsync();

        _radio.Reads(Lamp, ZhaClusters.Basic).Should().Be(1);
        _radio.Sent(0x25).Should().Equal("000701");
        _radio.Sent(0x03).Should().HaveCount(asked ? 1 : 0);
    }

    [Fact]
    public async Task A_tuya_clock_gets_the_time_of_the_configured_zone_since_the_year_it_counts_from()
    {
        _time.SetUtcNow(new DateTimeOffset(2026, 7, 1, 12, 0, 0, TimeSpan.Zero));
        _options.TimeZone = "Europe/Warsaw";
        _network.Receive(Tuya("_TZE200_bvu2wnxz", sleepy: true));

        _network.Receive(TuyaFrame(0x24, "0001"));

        var seconds = (uint)(_time.GetUtcNow() - new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero)).TotalSeconds;
        await SentAsync(0x24, $"0800{seconds:x8}{seconds + 7200:x8}");
    }

    [Fact]
    public void A_datapoint_of_an_unknown_tuya_model_is_logged_once_with_its_value()
    {
        var logger = new RecordingLogger<ZigbeeNetwork>();
        using var network = Build(logger);
        network.Receive(Tuya("_TZE200_unheardof", sleepy: true));

        network.Receive(TuyaFrame(0x02, "0001" + "0201000101"));
        network.Receive(TuyaFrame(0x02, "0002" + "0201000100"));
        network.Receive(TuyaFrame(0x02, "0003" + "0600000309f6ff"));

        logger.Entries.Where(entry => entry.Message.Contains("not in the table of Tuya models")).Select(entry => entry.Message).Should()
            .SatisfyRespectively(
                first => first.Should().Contain("datapoint 2 ").And.EndWith("value 1"),
                second => second.Should().Contain("datapoint 6 ").And.EndWith("value 09f6ff"));
    }

    [Theory]
    [InlineData("0001")]
    [InlineData("00010102")]
    [InlineData("0001010200040000")]
    [InlineData("")]
    public void A_damaged_tuya_report_changes_nothing(string payload)
    {
        _network.Receive(Tuya("_TZE200_bvu2wnxz", sleepy: true));

        _network.Receive(TuyaFrame(0x02, payload));

        _network.BuildSnapshot().States.Should().NotContain(state => state.Telemetry.ContainsKey(ZhaTelemetryKeys.Readings));
    }

    [Fact]
    public void Tuya_numbers_keep_their_sign_and_short_raw_datapoints_their_bytes()
    {
        TuyaFrames.Read(Convert.FromHexString("0001" + "05020004fffffff6" + "0a0500020102"))!.Select(report => report.Number).Should().Equal(-10, 258);
        TuyaFrames.Read(Convert.FromHexString("0001" + "0600000309f6ff"))!.Single().Data.Should().Equal(0x09, 0xf6, 0xff);
    }

    private sealed class FakeRadio(Action changed) : IRadio
    {
        private static readonly IReadOnlyDictionary<int, double?> Nothing = new Dictionary<int, double?>();
        private readonly ConcurrentQueue<RadioRequest> _requests = new();

        public RadioStatus? Status { get; } = new(true, null);

        public RadioRequest[] Requests => _requests.ToArray();

        public ConcurrentDictionary<string, byte> Silent { get; } = new();

        public ConcurrentDictionary<string, byte> Refused { get; } = new();

        public ConcurrentDictionary<string, Task> Held { get; } = new();

        public ConcurrentDictionary<string, Task> HeldReads { get; } = new();

        public bool RefusesToOpen { get; set; }

        public string? RemovalError { get; set; }

        public Action<RadioEvent>? Received { get; set; }

        public ConcurrentDictionary<(string Ieee, int Cluster), IReadOnlyDictionary<int, double?>> Answers { get; } = new();

        public int Reads(string ieee, int cluster) => Requests.Count(request => request.Op == "read" && request.Ieee == ieee && request.Cluster == cluster);

        public IReadOnlyList<string> Commands(string ieee) => [.. Requests.Where(request => request.Op == "command" && request.Ieee == ieee).Select(request => request.Name!)];

        public IReadOnlyList<string> Sent(int command) => [.. Requests.Where(request => request.Op == "send" && request.Command == command).Select(request => request.Payload!)];

        public Task<string?> StartNewNetworkAsync(CancellationToken cancellationToken) => Task.FromResult<string?>(null);

        public async Task<RadioResponse> RequestAsync(RadioRequest request, CancellationToken cancellationToken)
        {
            _requests.Enqueue(request);
            changed();
            if (request is { Op: "permit", Seconds: > 0 } && RefusesToOpen) return new RadioResponse(0, new RadioFailure("coordinator", "no"));
            if (request.Ieee is not { } ieee) return new RadioResponse(0);
            if (request.Op == "command" && Held.TryGetValue(ieee, out var held)) await held.WaitAsync(cancellationToken);
            if (request.Op == "read" && HeldReads.TryGetValue(ieee, out var reading)) await reading.WaitAsync(cancellationToken);
            if (Silent.ContainsKey(ieee)) return new RadioResponse(0, new RadioFailure("timeout", "no response"));
            if (request.Op == "command" && Refused.ContainsKey(ieee)) return new RadioResponse(0, new RadioFailure("refused", "status 1"));
            if (request.Op == "remove" && RemovalError is { } code) return new RadioResponse(0, new RadioFailure(code, "no"));
            if (request.Op != "read") return new RadioResponse(0);
            var values = Answers.GetValueOrDefault((ieee, request.Cluster!.Value), Nothing);
            Received?.Invoke(new RadioAttributes(ieee, request.Endpoint!.Value, request.Cluster!.Value, values));
            return new RadioResponse(0, Values: values);
        }
    }
}
