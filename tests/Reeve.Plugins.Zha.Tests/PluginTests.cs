using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Reeve.Adapters.Protocol;
using Reeve.Adapters.Zha.TestSupport;
using Reeve.Adapters.Zha.Contracts;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Diagnostics;
using Reeve.PluginAuthoring.TestKit;
using Xunit;
using static Reeve.Plugins.Zha.Tests.TestDevices;

namespace Reeve.Plugins.Zha.Tests;

public sealed class PluginTests : IAsyncDisposable
{
    private const string SourceId = $"default:{Ieee}";

    private static readonly ZhaDevice Plug = Device(Endpoint(1, 0x0051, [ZhaClusters.OnOff, ZhaClusters.ElectricalMeasurement]));

    private readonly FakePluginHostServices _services = new();
    private readonly FakeSender _sender = new();
    private readonly ZhaPlugin _plugin;

    public PluginTests()
    {
        _services.With<IWorkloadCommandSender>(_sender);
        _plugin = Create(_services);
    }

    private static ZhaPlugin Create(IPluginHostServices services) => new(Guid.NewGuid(), new Dictionary<string, string>(), services);

    public async ValueTask DisposeAsync()
    {
        await _plugin.DisposeAsync();
        _services.Dispose();
    }

    private static DiscoveredDeviceMessage Described(ZhaDevice device) => new($"adapter:{device.Ieee}", "Maker",
        Metadata: new Dictionary<string, object> { [ZhaMetadataKeys.Device] = JsonSerializer.Serialize(device, ZhaPluginJson.Default.ZhaDevice) });

    private static DeviceStateMessage State(string key, object value, string ieee = Ieee) => new($"adapter:{ieee}", new Dictionary<string, object> { [key] = value });

    private static DeviceStateMessage Read(params (string Key, double Value)[] readings) =>
        State(ZhaTelemetryKeys.Readings, JsonSerializer.Serialize(Readings(readings), ZhaPluginJson.Default.DictionaryStringDouble));

    private Task SwitchOnAsync() =>
        _plugin.SendDeviceCommandAsync(SourceId, new DeviceCommand(DeviceType.Outlet, [DeviceCommandValue.Toggle("outlet.channels[1].isOn", true)]), CancellationToken.None);

    [Fact]
    public async Task A_stopped_plugin_can_be_disposed_again_and_again()
    {
        await _plugin.StartAsync(CancellationToken.None);

        await _plugin.StopAsync(CancellationToken.None);
        await _plugin.DisposeAsync();

        await _plugin.Invoking(plugin => plugin.DisposeAsync().AsTask()).Should().NotThrowAsync();
    }

    [Fact]
    public async Task A_session_holder_that_cannot_be_read_is_logged()
    {
        var logger = new RecordingLogger();
        using var services = new FakePluginHostServices(logger);
        services.With<IWorkloadCommandSender>(new FakeSender { Ownership = () => throw new TimeoutException("no answer") });
        await using var plugin = Create(services);

        await plugin.StartAsync(CancellationToken.None);

        logger.Entries.Should().Contain(entry => entry.Level == LogLevel.Debug && entry.Message.EndsWith("could not read who holds the adapter session"));
    }

    [Fact]
    public async Task A_command_never_changes_the_state_by_itself()
    {
        await _plugin.IngestDiscoveredDeviceAsync(Described(Plug));
        await _plugin.IngestDeviceStateAsync(Read(("1/0006/0000", 0)));

        await SwitchOnAsync();

        _sender.Sent.Should().ContainSingle();
        _services.DeviceEventSink.CanonicalStateChanges.Should().ContainSingle().Which.State.Should().BeOfType<OutletDevice>().Which.Channels.Single().IsOn.Should().BeFalse();
    }

    [Theory]
    [InlineData(ZhaErrorCodes.DeviceTimeout, typeof(TimeoutException))]
    [InlineData(ZhaErrorCodes.DeviceRefused, typeof(InvalidOperationException))]
    public async Task A_command_the_device_did_not_confirm_fails_with_the_reason(string code, Type expected)
    {
        await _plugin.IngestDiscoveredDeviceAsync(Described(Plug));
        _sender.Answer = command => new AdapterCommandResponse(command.CorrelationId, false, code, "the reason");

        var thrown = (await FluentActions.Awaiting(SwitchOnAsync).Should().ThrowAsync<Exception>()).Which;
        thrown.Should().BeOfType(expected);
        thrown.Message.Should().Be("the reason");
    }

    [Fact]
    public async Task Readings_are_published_again_when_their_scale_becomes_known_and_not_on_a_mere_repetition()
    {
        await _plugin.IngestDiscoveredDeviceAsync(Described(Plug));
        await _plugin.IngestDeviceStateAsync(Read(("1/0006/0000", 1), ("1/0b04/050b", 500)));
        await _plugin.IngestDiscoveredDeviceAsync(Described(Plug));
        _services.DeviceEventSink.CanonicalStateChanges.Should().HaveCount(1);

        await _plugin.IngestDiscoveredDeviceAsync(Described(Plug.With(("1/0b04/0604", 1), ("1/0b04/0605", 10))));

        ((OutletDevice)_services.DeviceEventSink.CanonicalStateChanges.Last().State).Power!.Power.Should().Be(50);
    }

    [Fact]
    public async Task A_replica_that_only_watches_publishes_nothing_and_takes_over_with_the_full_state()
    {
        var watching = _plugin;
        await watching.ObserveAsync(Observed("discovered", JsonSerializer.Serialize(Described(Plug), ZhaPluginJson.Default.DiscoveredDeviceMessage)), default);
        await watching.ObserveAsync(Observed("state", JsonSerializer.Serialize(Read(("1/0006/0000", 1)), ZhaPluginJson.Default.DeviceStateMessage)), default);
        _services.DeviceEventSink.Discovered.Should().BeEmpty();
        _services.DeviceEventSink.CanonicalStateChanges.Should().BeEmpty();
        var checkpoint = await ((IAdapterObservationCheckpointSource)_plugin).CreateCheckpointAsync(null!, default);

        using var services = new FakePluginHostServices();
        services.With<IWorkloadCommandSender>(_sender);
        await using var successor = Create(services);
        await ((IAdapterObservationConsumer)successor).ObserveAsync(Observed("state", "{\"externalId\":\"adapter:unknown\",\"telemetry\":{}}"), default);
        await ((IAdapterObservationCheckpointSource)successor).RestoreCheckpointAsync(null!, checkpoint!.Json, default);
        await successor.SendDeviceCommandAsync(SourceId, new DeviceCommand(DeviceType.Outlet, [DeviceCommandValue.Toggle("outlet.channels[1].isOn", false)]), CancellationToken.None);
        await successor.IngestDiscoveredDeviceAsync(Described(Plug.With(("1/0b04/0604", 1), ("1/0b04/0605", 10))));

        ((OutletDevice)services.DeviceEventSink.CanonicalStateChanges.Single().State).Channels.Single().IsOn.Should().BeTrue();
    }

    private static AdapterObservation Observed(string kind, string payload) => new(null!, Guid.NewGuid(), 1, kind, payload, "id", DateTimeOffset.UnixEpoch);

    [Fact]
    public async Task State_of_a_device_nobody_described_is_ignored()
    {
        await _plugin.IngestDeviceStateAsync(Read(("1/0006/0000", 1)));
        await _plugin.IngestDeviceStateAsync(State(ZhaTelemetryKeys.Reachable, true));

        _services.DeviceEventSink.CanonicalStateChanges.Should().BeEmpty();
        _services.DeviceEventSink.AvailabilityChanges.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Only_a_requested_removal_deletes_the_device(bool requested)
    {
        await _plugin.IngestDiscoveredDeviceAsync(Described(Plug));

        await _plugin.IngestDeviceStateAsync(State(ZhaTelemetryKeys.Removed, requested));

        _services.DeviceEventSink.Removed.Should().HaveCount(requested ? 1 : 0);
        _services.DeviceEventSink.AvailabilityChanges.Should().HaveCount(requested ? 0 : 1);
        _plugin.KnownDevices.Should().HaveCount(requested ? 0 : 1, "a device of a former network can still be chosen for removal");
    }

    [Fact]
    public async Task A_lost_coordinator_is_named_in_the_health_and_takes_the_devices_offline()
    {
        await _plugin.IngestDiscoveredDeviceAsync(Described(Plug));
        var lost = State(ZhaTelemetryKeys.CoordinatorReady, false, ZhaExternalIds.CoordinatorSuffix);
        lost.Telemetry[ZhaTelemetryKeys.CoordinatorError] = "The stick is gone.";

        await _plugin.IngestDeviceStateAsync(lost);

        _plugin.GetHealth().Should().Match<PluginHealthReport>(health => health.Status == PluginHealthStatus.Unhealthy && health.Message!.Contains("The stick is gone."));
        _services.DeviceEventSink.AvailabilityChanges.Should().ContainSingle().Which.Online.Should().BeFalse();
    }

    [Fact]
    public async Task A_lost_network_is_an_issue_until_the_coordinator_is_ready_again()
    {
        var lost = State(ZhaTelemetryKeys.CoordinatorReady, false, ZhaExternalIds.CoordinatorSuffix);
        lost.Telemetry[ZhaTelemetryKeys.CoordinatorError] = "It reports no network.";
        lost.Telemetry[ZhaTelemetryKeys.CoordinatorProblem] = ZhaCoordinatorProblems.NetworkLost;

        await _plugin.IngestDeviceStateAsync(lost);
        _services.InMemoryIssueRegistry.OpenIssues.Values.Should().ContainSingle().Which.FixHint.Should().Contain("Start a new Zigbee network");

        await _plugin.IngestDeviceStateAsync(State(ZhaTelemetryKeys.CoordinatorReady, true, ZhaExternalIds.CoordinatorSuffix));
        _services.InMemoryIssueRegistry.OpenIssues.Should().BeEmpty();
    }

    [Fact]
    public async Task Every_light_of_a_module_is_a_device_of_its_own()
    {
        var dimmer = Device(Endpoint(1, 0x0101, [ZhaClusters.OnOff, ZhaClusters.Level]), Endpoint(2, 0x0101, [ZhaClusters.OnOff, ZhaClusters.Level]));
        await _plugin.IngestDiscoveredDeviceAsync(Described(dimmer));
        await _plugin.IngestDeviceStateAsync(Read(("1/0006/0000", 0), ("2/0006/0000", 1), ("2/0008/0000", 127)));

        _services.DeviceEventSink.Discovered.Select(device => device.SourceId).Should().Equal(SourceId, $"{SourceId}_ep2");
        var states = _services.DeviceEventSink.CanonicalStateChanges.ToDictionary(change => change.DeviceSourceId, change => (LightDevice)change.State);
        states[SourceId].IsOn.Should().BeFalse();
        states[$"{SourceId}_ep2"].Should().Match<LightDevice>(light => light.IsOn && light.Brightness == 50);

        await _plugin.SendDeviceCommandAsync($"{SourceId}_ep2", new DeviceCommand(DeviceType.Light, [DeviceCommandValue.Toggle("light.isOn", false)]), CancellationToken.None);
        JsonSerializer.Deserialize(_sender.Sent.Single().PayloadJson!, ZhaPluginJson.Default.ZhaDeviceCommand)!.Steps.Single().Endpoint.Should().Be(2);

        await _plugin.IngestDeviceStateAsync(State(ZhaTelemetryKeys.Removed, true));
        _services.DeviceEventSink.Removed.Should().HaveCount(2);
    }

    [Fact]
    public async Task A_remote_control_publishes_its_battery()
    {
        await _plugin.IngestDiscoveredDeviceAsync(Described(Device(Endpoint(1, 0x0820, [ZhaClusters.Power], [ZhaClusters.OnOff]))));
        await _plugin.IngestDeviceStateAsync(Read(("1/0001/0021", 150)));

        _services.DeviceEventSink.CanonicalStateChanges.Single().State.Should().BeOfType<SceneControllerDevice>().Which.BatteryLevel.Should().Be(75);
    }

    [Fact]
    public async Task A_device_the_adapter_no_longer_knows_is_offline()
    {
        await _plugin.IngestDiscoveredDeviceAsync(Described(Plug));
        await _plugin.IngestDeviceStateAsync(State(ZhaTelemetryKeys.Reachable, true));
        var ready = State(ZhaTelemetryKeys.CoordinatorReady, true, ZhaExternalIds.CoordinatorSuffix);

        ready.Telemetry[ZhaTelemetryKeys.KnownDevices] = Ieee;
        await _plugin.IngestDeviceStateAsync(ready);
        _services.DeviceEventSink.AvailabilityChanges.Should().ContainSingle();
        ready.Telemetry[ZhaTelemetryKeys.KnownDevices] = "";
        await _plugin.IngestDeviceStateAsync(ready);

        _services.DeviceEventSink.AvailabilityChanges.Last().Online.Should().BeFalse();
    }

    [Fact]
    public async Task A_release_names_the_button_that_was_held()
    {
        await _plugin.IngestDiscoveredDeviceAsync(Described(Device(Endpoint(1, 0x0820, [ZhaClusters.Power], [ZhaClusters.OnOff, ZhaClusters.Level]))));

        await SendAsync(ZhaClusters.Level, 0x05, ("move_mode", 1));
        await SendAsync(ZhaClusters.Level, 0x07);
        await SendAsync(ZhaClusters.Level, 0x07);
        await SendAsync(ZhaClusters.OnOff, 0x00);

        _services.DeviceEventSink.DeviceEvents.Select(sent => (sent.Event.EventType, sent.Event.Payload.ButtonIndex)).Should().Equal(
            (DeviceEventTypeTokens.ButtonHold, 3), (DeviceEventTypeTokens.ButtonRelease, 3), (DeviceEventTypeTokens.ButtonRelease, null), (DeviceEventTypeTokens.ButtonSingleClick, 1));
    }

    private Task SendAsync(int cluster, int command, params (string Key, double Value)[] fields) => _plugin.IngestDeviceStateAsync(State(ZhaTelemetryKeys.Event,
        JsonSerializer.Serialize(new ZhaRemoteEvent(1, cluster, command, Readings(fields)), ZhaPluginJson.Default.ZhaRemoteEvent)));

    private sealed class FakeSender : IWorkloadCommandSender
    {
        public List<AdapterCommand> Sent { get; } = [];

        public Func<AdapterCommand, AdapterCommandResponse> Answer { get; set; } = command => new AdapterCommandResponse(command.CorrelationId, true);

        public ValueTask<WorkloadCommandDispatch> SendAdapterCommandAsync(string workloadId, AdapterCommand command, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<WorkloadCommandAwaitResult> SendAdapterCommandAndAwaitAsync(string workloadId, AdapterCommand command, TimeSpan timeout, CancellationToken ct = default)
        {
            Sent.Add(command);
            return Task.FromResult(WorkloadCommandAwaitResult.Completed(Answer(command)));
        }

        public Func<WorkloadSessionOwnership> Ownership { get; set; } = () => WorkloadSessionOwnership.Local;

        public ValueTask<WorkloadSessionOwnership> GetSessionOwnershipAsync(string workloadId, CancellationToken ct = default) => ValueTask.FromResult(Ownership());
    }
}
