using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Configuration;
using Reeve.PluginAbstractions.Diagnostics;
using Xunit;

namespace Reeve.Adapters.Zha.SimulatorTests;

public abstract class OwnSimulation : IAsyncLifetime
{
    protected ZigbeeSimulation Simulation { get; } = new();

    public ValueTask InitializeAsync() => Simulation.InitializeAsync();

    public async ValueTask DisposeAsync()
    {
        await Simulation.DisposeAsync();
        GC.SuppressFinalize(this);
    }

    protected Task SwitchPlugAsync(bool on) =>
        Simulation.CommandAsync(Devices.Plug, DeviceType.Outlet, DeviceCommandValue.Toggle("outlet.channels[1].isOn", on));
}

public sealed class RestartTests : OwnSimulation
{
    [Fact]
    public async Task The_network_and_every_device_survive_a_restart_of_the_adapter()
    {
        var before = Descriptions();
        Simulation.Sink.Reset();

        await Simulation.RestartAdapterAsync();

        await Simulation.UntilAsync(() => Descriptions().Count == Devices.InTheFirstPairing ? Simulation : null, "every device after the restart");
        await Simulation.StateAsync<OutletDevice>(Devices.Plug, _ => true);
        Descriptions().Should().BeEquivalentTo(before);
        await SwitchPlugAsync(true);
        await Simulation.StateAsync<OutletDevice>(Devices.Plug, plug => plug.Channels.Single().IsOn);
        Simulation.LastState(Devices.Climate).Should().BeNull("a sleeping sensor has reported nothing since the restart");
        await Simulation.Coordinator.SetAsync(Devices.Climate, 0x0402, 0x0000, 2000);
        await Simulation.StateAsync<SensorDevice>(Devices.Climate, sensor => sensor.Temperature == 20);
    }

    private Dictionary<string, Type> Descriptions() =>
        Simulation.Sink.Discovered.GroupBy(device => device.SourceId).ToDictionary(group => group.Key, group => group.Last().GetType());
}

public sealed class ConnectionTests : OwnSimulation
{
    [Fact]
    public async Task A_command_whose_answer_breaks_off_with_the_connection_fails_and_the_network_comes_back()
    {
        Assert.SkipUnless(SimulatedCoordinator.IsInTheNetwork, "a serial line does not break off");
        await Simulation.Coordinator.CutConnectionInTheNextFrameAsync();

        await FluentActions.Awaiting(() => SwitchPlugAsync(true)).Should().ThrowAsync<InvalidOperationException>().WithMessage("*Zigbee coordinator*");

        await RecoverAsync();
    }

    [Fact]
    public async Task A_coordinator_that_restarts_resumes_its_network()
    {
        Assert.SkipUnless(SimulatedCoordinator.IsInTheNetwork, "a serial line does not break off");
        await Simulation.Coordinator.RestartAsync();

        await RecoverAsync();
    }

    [Fact]
    public async Task Another_client_at_the_coordinator_is_noticed_and_the_network_is_taken_back()
    {
        Assert.SkipUnless(SimulatedCoordinator.IsInTheNetwork, "a serial port has one user");
        using var intruder = await Simulation.Coordinator.ConnectAnotherClientAsync();

        await RecoverAsync();
    }

    private async Task RecoverAsync()
    {
        await Simulation.HealthAsync(PluginHealthStatus.Unhealthy);
        await Simulation.HealthAsync(PluginHealthStatus.Healthy);
        await SwitchPlugAsync(false);
        await SwitchPlugAsync(true);
        await Simulation.StateAsync<OutletDevice>(Devices.Plug, plug => plug.Channels.Single().IsOn);
    }
}

public sealed class SilentDeviceTests : OwnSimulation
{
    [Fact]
    public async Task A_device_without_power_fails_its_command_while_the_others_go_on()
    {
        await Simulation.Coordinator.SilenceAsync(Devices.Bulb, true);

        var unanswered = () => Simulation.CommandAsync(Devices.Bulb, DeviceType.Light, DeviceCommandValue.Toggle("light.isOn", true));
        await unanswered.Should().ThrowAsync<TimeoutException>();
        await SwitchPlugAsync(true);
        await Simulation.StateAsync<OutletDevice>(Devices.Plug, plug => plug.Channels.Single().IsOn);
    }

    [Fact]
    public async Task Removing_a_silent_device_asks_first_and_then_removes_it_by_force()
    {
        await Simulation.Coordinator.SilenceAsync(Devices.Blind, true);
        (await RemoveAsync(Devices.Blind, force: false)).Should().BeOfType<ConfigFlowResult.Retry>();

        (await RemoveAsync(Devices.Blind, force: true)).Should().BeOfType<ConfigFlowResult.Finish>();

        await Simulation.UntilAsync(() => Simulation.Sink.Removed.Contains(ZigbeeSimulation.SourceId(Devices.Blind)) ? Simulation : null, "the removal");
    }

    [Fact]
    public async Task Removing_a_device_makes_it_leave_the_network()
    {
        (await RemoveAsync(Devices.Plug, force: false)).Should().BeOfType<ConfigFlowResult.Finish>();

        await Simulation.UntilAsync(() => Simulation.Sink.Removed.Contains(ZigbeeSimulation.SourceId(Devices.Plug)) ? Simulation : null, "the removal");
        ((bool)(await Simulation.Coordinator.DeviceAsync(Devices.Plug))["joined"]!).Should().BeFalse();
        await FluentActions.Awaiting(() => SwitchPlugAsync(true)).Should().ThrowAsync<KeyNotFoundException>();
    }

    private Task<ConfigFlowResult> RemoveAsync(string ieee, bool force) =>
        Simulation.SubmitAsync("remove-device", "removal", "remove-choose", new() { ["Device"] = ieee, ["Force"] = force });
}

public sealed class CoordinatorTests : OwnSimulation
{
    [Fact]
    public async Task An_unplugged_coordinator_takes_every_device_offline_and_is_named_as_the_cause()
    {
        await Simulation.Coordinator.UnplugAsync();

        await Simulation.HealthAsync(PluginHealthStatus.Unhealthy);
        await Simulation.AvailabilityAsync(Devices.Plug, online: false);
        await Simulation.AvailabilityAsync(Devices.Climate, online: false);
        await FluentActions.Awaiting(() => SwitchPlugAsync(true)).Should().ThrowAsync<InvalidOperationException>().WithMessage("*coordinator is not available*");
    }

    [Fact]
    public async Task Frames_damaged_on_the_serial_line_are_sent_again()
    {
        Assert.SkipUnless(SimulatedCoordinator.Kind.StartsWith("ember", StringComparison.Ordinal), "only this protocol repeats frames");
        await Simulation.Coordinator.DamageAsync(2);

        await SwitchPlugAsync(true);

        await Simulation.StateAsync<OutletDevice>(Devices.Plug, plug => plug.Channels.Single().IsOn);
        ((int)(await Simulation.Coordinator.AskAsync(new { action = "state" }))["undamaged"]!).Should().Be(0);
    }

    [Fact]
    public async Task Another_network_key_leaves_the_coordinators_network_alone()
    {
        await Simulation.StartAdapterAsync("0f1e2d3c4b5a69788796a5b4c3d2e1f0");
        await Simulation.HealthAsync(PluginHealthStatus.Unhealthy, "The network key is not the one");

        await Simulation.StartAdapterAsync(Simulation.NetworkKey);
        await Simulation.HealthAsync(PluginHealthStatus.Healthy);
    }

    [Fact]
    public async Task An_adapter_without_stored_data_leaves_a_foreign_network_alone_and_continues_its_own()
    {
        var changes = await Simulation.Coordinator.ChangesAsync();
        await Simulation.StartAdapterWithoutDataAsync("0f1e2d3c4b5a69788796a5b4c3d2e1f0");
        await Simulation.HealthAsync(PluginHealthStatus.Unhealthy, "another Zigbee network");

        await Simulation.StartAdapterWithoutDataAsync(Simulation.NetworkKey);
        await Simulation.NetworkUpAsync();

        (await Simulation.Coordinator.ChangesAsync()).Should().Be(changes);
    }

    [Fact]
    public async Task The_network_key_appears_in_no_log_no_frame_and_no_file()
    {
        await SwitchPlugAsync(true);

        string.Join('\n', Simulation.AdapterOutput).Should().NotContainEquivalentOf(Simulation.NetworkKey);
        string.Join('\n', Simulation.Host.Frames.Frames.Select(frame => frame.Envelope.Payload.ToString())).Should().NotContainEquivalentOf(Simulation.NetworkKey);
        var files = Simulation.AdapterData.GetFiles("*", SearchOption.AllDirectories);
        files.Should().NotBeEmpty();
        var raw = Convert.FromHexString(Simulation.NetworkKey);
        foreach (var file in files)
        {
            (await File.ReadAllTextAsync(file.FullName)).Should().NotContainEquivalentOf(Simulation.NetworkKey);
            (await File.ReadAllBytesAsync(file.FullName)).AsSpan().IndexOf(raw).Should().Be(-1);
        }
    }
}

public sealed class NetworkIdentityTests : OwnSimulation
{
    private const string NewKey = "7d1f0c5ae98b42633f0e8d7c6b5a4910";

    [Fact]
    public async Task A_coordinator_that_lost_its_network_gets_a_new_one_only_when_the_operator_confirms()
    {
        await Simulation.Coordinator.EraseAsync();
        var changes = await Simulation.Coordinator.ChangesAsync();
        await Simulation.RestartAdapterAsync();
        await Simulation.HealthAsync(PluginHealthStatus.Unhealthy, "11 known devices");
        (await StartNewNetworkAsync(confirm: true)).Should().BeOfType<ConfigFlowResult.Error>("the former key must not be used again");

        await Simulation.StartAdapterAsync(NewKey);
        await Simulation.HealthAsync(PluginHealthStatus.Unhealthy, "The network key is not the one");
        (await StartNewNetworkAsync(confirm: false)).Should().BeOfType<ConfigFlowResult.Retry>();
        (await Simulation.Coordinator.ChangesAsync()).Should().Be(changes, "nobody has confirmed yet");

        (await StartNewNetworkAsync(confirm: true)).Should().BeOfType<ConfigFlowResult.Finish>();

        await Simulation.HealthAsync(PluginHealthStatus.Healthy);
        Simulation.Sink.Reset();
        (await Simulation.PairAsync("again")).Should().BeOfType<ConfigFlowResult.Finish>();
        await Simulation.DiscoveredAsync<DiscoveredOutletDevice>(Devices.Plug);
        await RestartAsync();
        await SwitchPlugAsync(true);
    }

    [Fact]
    public async Task A_new_network_is_not_started_on_a_coordinator_that_still_holds_one()
    {
        await Simulation.StartAdapterAsync(NewKey);
        await Simulation.HealthAsync(PluginHealthStatus.Unhealthy, "The network key is not the one");
        var changes = await Simulation.Coordinator.ChangesAsync();

        (await StartNewNetworkAsync(confirm: true)).Should().BeOfType<ConfigFlowResult.Error>().Which.Message.Should().Contain("another Zigbee network");

        (await Simulation.Coordinator.ChangesAsync()).Should().Be(changes);
        Simulation.Sink.Reset();
        await Simulation.StartAdapterAsync(Simulation.NetworkKey);
        await Simulation.DiscoveredAsync<DiscoveredOutletDevice>(Devices.Plug);
        await SwitchPlugAsync(true);
    }

    [Fact]
    public async Task A_coordinator_that_wrongly_denies_its_network_once_loses_nothing()
    {
        var changes = await Simulation.Coordinator.ChangesAsync();
        await Simulation.Coordinator.DenyItsNetworkOnceAsync();
        Simulation.Sink.Reset();
        await Simulation.RestartAdapterAsync();

        await Simulation.HealthAsync(PluginHealthStatus.Unhealthy, "reports no network");
        await Simulation.HealthAsync(PluginHealthStatus.Healthy);
        await Simulation.DiscoveredAsync<DiscoveredOutletDevice>(Devices.Plug);

        (await Simulation.Coordinator.ChangesAsync()).Should().Be(changes);
        await SwitchPlugAsync(true);
    }

    [Fact]
    public async Task The_network_is_recognised_after_it_changed_its_pan_id()
    {
        var changes = await Simulation.Coordinator.ChangesAsync();
        await Simulation.Coordinator.ChangePanIdAsync();

        await RestartAsync();

        await SwitchPlugAsync(true);
        (await Simulation.Coordinator.ChangesAsync()).Should().Be(changes);
    }

    private async Task RestartAsync()
    {
        Simulation.Sink.Reset();
        await Simulation.RestartAdapterAsync();
        await Simulation.DiscoveredAsync<DiscoveredOutletDevice>(Devices.Plug);
        await Simulation.HealthAsync(PluginHealthStatus.Healthy);
    }

    private Task<ConfigFlowResult> StartNewNetworkAsync(bool confirm) =>
        Simulation.SubmitAsync("new-network", "new", "new-network-confirm", new() { ["Confirm"] = confirm });
}

public sealed class PairingTests : OwnSimulation
{
    [Fact]
    public async Task A_later_device_pairs_alone_and_the_network_closes_behind_it()
    {
        var result = await Simulation.PairAsync("later", () => Simulation.Coordinator.AskAsync(new { action = "join", ieee = Devices.Latecomer }));

        result.Should().BeOfType<ConfigFlowResult.Finish>().Which.FinalConfig["Ieee"].Should().Be(Devices.Latecomer);
        await Simulation.StateAsync<LightDevice>(Devices.Latecomer, light => light.IsOn);
        (await Simulation.Coordinator.IsOpenAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task Only_one_pairing_runs_and_a_cancelled_one_closes_the_network()
    {
        (await StartAsync("one")).Should().BeOfType<ConfigFlowResult.NextStep>();
        (await Simulation.Coordinator.IsOpenAsync()).Should().BeTrue();
        (await StartAsync("two")).Should().BeOfType<ConfigFlowResult.Error>();

        await Simulation.Flow("pair-device").OnFlowEndedAsync("one", ConfigFlowEndReason.Aborted, CancellationToken.None);

        (await Simulation.Coordinator.IsOpenAsync()).Should().BeFalse();
        (await StartAsync("two")).Should().BeOfType<ConfigFlowResult.NextStep>();
    }

    [Fact]
    public async Task An_install_code_with_a_wrong_checksum_is_refused_before_the_network_opens()
    {
        var result = await Simulation.SubmitAsync("pair-device", "code", "pair-start",
            new() { ["Seconds"] = "60", ["InstallCode"] = "83FED3407A939723A5C639B26916D5050000", ["Ieee"] = Devices.Latecomer });

        result.Should().BeOfType<ConfigFlowResult.Retry>();
        (await Simulation.Coordinator.IsOpenAsync()).Should().BeFalse();
    }

    private Task<ConfigFlowResult> StartAsync(string flowId) =>
        Simulation.SubmitAsync("pair-device", flowId, "pair-start", new() { ["Seconds"] = "60" });
}
