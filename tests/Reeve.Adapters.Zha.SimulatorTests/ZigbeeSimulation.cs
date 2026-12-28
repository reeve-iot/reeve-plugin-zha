using System.Security.Cryptography;
using System.Text;
using Reeve.Adapters.Zha.TestSupport;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Actions;
using Reeve.PluginAbstractions.Configuration;
using Reeve.PluginAbstractions.Diagnostics;
using Reeve.PluginAuthoring.TestKit;
using Xunit;

namespace Reeve.Adapters.Zha.SimulatorTests;

[CollectionDefinition(Name)]
public sealed class SimulationCollection : ICollectionFixture<ZigbeeSimulation>
{
    public const string Name = "Zigbee simulation";
}

public static class Devices
{
    public const string Plug = "00158d0000000001";
    public const string Climate = "00158d0000000002";
    public const string Bulb = "00158d0000000003";
    public const string Contact = "00158d0000000004";
    public const string Blind = "00158d0000000005";
    public const string Lock = "00158d0000000006";
    public const string Thermostat = "00158d0000000007";
    public const string Remote = "00158d0000000008";
    public const string Latecomer = "00158d0000000009";
    public const string TuyaThermostat = "00158d000000000a";
    public const string TuyaSwitch = "00158d000000000b";
    public const string TuyaClimate = "00158d000000000c";

    public const int InTheFirstPairing = 11;
}

public sealed class ZigbeeSimulation : IAsyncLifetime
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(40);

    private readonly ChangeSignal _changed = new();
    private readonly Guid _workload = Guid.NewGuid();
    private AdapterProcess? _adapter;

    public SimulatedCoordinator Coordinator { get; private set; } = null!;

    public ReeveHost Host { get; private set; } = null!;

    public string NetworkKey { get; } = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));

    public IReadOnlyList<string> AdapterOutput => _adapter!.Output;

    public async Task<IReadOnlyCollection<byte[]>> AdapterFilesAsync() => (await _adapter!.FilesAsync()).Values;

    public async Task<byte[]> AdapterFileAsync(string name) => (await _adapter!.FilesAsync())[name];

    public RecordingDeviceEventSink Sink => Host.Services.DeviceEventSink;

    public async ValueTask InitializeAsync()
    {
        using var deadline = new CancellationTokenSource(Deadline);
        Coordinator = await SimulatedCoordinator.StartAsync(deadline.Token);
        Host = await ReeveHost.StartAsync(_workload, _changed.Raise, deadline.Token);
        await StartAdapterAsync(NetworkKey);
        await HealthAsync(PluginHealthStatus.Healthy);
        await PairAsync("first pairing");
        await UntilAsync(() => Sink.Discovered.Select(device => device.SourceId).Distinct().Count() == Devices.InTheFirstPairing ? Sink : null, "every device");
        await StateAsync<OutletDevice>(Devices.Plug, plug => plug.Power?.Voltage is not null);
    }

    public Task StartAdapterAsync(string networkKey) => _adapter is null ? StartAdapterWithoutDataAsync(networkKey) : _adapter.RestartAsync(networkKey);

    public Task NetworkUpAsync() =>
        UntilAsync(() => AdapterOutput.Any(line => line.Contains("Zigbee network up", StringComparison.Ordinal)) ? this : null, "the network to come up");

    public async Task StartAdapterWithoutDataAsync(string networkKey)
    {
        if (_adapter is not null) await _adapter.DisposeAsync();
        _adapter = AdapterProcess.Start(Coordinator.Port, Host.GatewayUrl, _workload, networkKey, _changed.Raise);
    }

    public async Task UseCoordinatorAsync(string kind)
    {
        await _adapter!.DisposeAsync();
        _adapter = null;
        await Coordinator.DisposeAsync();
        Coordinator = await SimulatedCoordinator.StartAsync(CancellationToken.None, kind);
        await StartAdapterAsync(NetworkKey);
    }

    public async Task ExchangeCoordinatorAsync(string kind, string networkKey)
    {
        await Coordinator.DisposeAsync();
        Coordinator = await SimulatedCoordinator.StartAsync(CancellationToken.None, kind);
        await _adapter!.RestartAsync(networkKey, Coordinator.Port);
    }

    public Task RestartAdapterAsync() => _adapter!.RestartAsync();

    public IInstanceActionFlow Flow(string actionId) =>
        ((IInstanceActionFlowProvider)Host.Plugin).InstanceActionFlows.Single(flow => flow.ActionId == actionId);

    public Task<ConfigFlowResult> SubmitAsync(string actionId, string flowId, string stepId, Dictionary<string, object?>? answers = null) =>
        Flow(actionId).SubmitAsync(stepId, answers ?? [], new InstanceActionContext
        {
            FlowId = flowId,
            UserId = Guid.NewGuid(),
            PluginInstanceId = Guid.NewGuid(),
            ActionId = actionId,
            PriorStepAnswers = new Dictionary<string, IReadOnlyDictionary<string, object?>>(),
            HostServices = Host.Services,
        }, CancellationToken.None);

    public async Task<ConfigFlowResult> PairAsync(string flowId, Func<Task>? whenOpen = null)
    {
        var started = await SubmitAsync("pair-device", flowId, "pair-start", new() { ["Seconds"] = "60" });
        if (started is not ConfigFlowResult.NextStep) return started;
        if (whenOpen is not null) await whenOpen();
        while (true)
        {
            var frames = Host.Frames.Frames.Count;
            if (await SubmitAsync("pair-device", flowId, "pair-wait") is var result and not ConfigFlowResult.Poll) return result;
            await UntilAsync(() => Host.Frames.Frames.Count > frames + 1 ? Host : null, "news about the pairing");
        }
    }

    public Task CommandAsync(string ieee, DeviceType type, params DeviceCommandValue[] values) =>
        Host.Input.SendDeviceCommandAsync(SourceId(ieee), new DeviceCommand(type, values), CancellationToken.None);

    public static string SourceId(string ieee) => $"default:{ieee}";

    public Task<TDevice> DiscoveredAsync<TDevice>(string ieee) where TDevice : TypedDiscoveredDevice =>
        UntilAsync(() => Sink.Discovered.LastOrDefault(device => device.SourceId == SourceId(ieee)) as TDevice, $"{ieee} to be a {typeof(TDevice).Name}");

    public Task<TState> StateAsync<TState>(string ieee, Func<TState, bool> expected) where TState : CanonicalDevice =>
        UntilAsync(() => LastState(ieee) is TState state && expected(state) ? state : null, $"the expected {typeof(TState).Name} state of {ieee}");

    public CanonicalDevice? LastState(string ieee) =>
        Sink.CanonicalStateChanges.LastOrDefault(change => change.DeviceSourceId == SourceId(ieee))?.State;

    public Task<DeviceEventOccurredEvent> EventAsync(string ieee, Func<DeviceEventOccurredEvent, bool> expected) =>
        UntilAsync(() => Sink.DeviceEvents.LastOrDefault(occurred => occurred.DeviceSourceId == SourceId(ieee) && expected(occurred.Event))?.Event, $"the expected event of {ieee}");

    public Task AvailabilityAsync(string ieee, bool online) =>
        UntilAsync(() => Sink.AvailabilityChanges.LastOrDefault(change => change.DeviceSourceId == SourceId(ieee)) is { } change && change.Online == online ? change : null,
            $"{ieee} to be {(online ? "online" : "offline")}");

    public Task ReturnedAsync(string ieee, int times) => UntilAsync(() =>
    {
        var changes = Sink.AvailabilityChanges.Where(change => change.DeviceSourceId == SourceId(ieee)).ToList();
        return changes.Count(change => !change.Online) == times && changes[^1].Online ? changes : null;
    }, $"{ieee} to return for the {times}. time");

    public Task<PluginHealthReport> HealthAsync(PluginHealthStatus status, string containing = "") =>
        UntilAsync(() => Host.Plugin.GetHealth() is { } health && health.Status == status && health.Message!.Contains(containing, StringComparison.Ordinal) ? health : null,
            $"the plugin to be {status}");

    public Task<T> UntilAsync<T>(Func<T?> read, string awaited) where T : class =>
        _changed.UntilAsync(read, () => $"{awaited}.\n{Transcript()}", Deadline);

    private string Transcript()
    {
        var text = new StringBuilder();
        foreach (var device in Sink.Discovered.GroupBy(device => device.SourceId)) text.AppendLine($"discovered {device.Last()}");
        foreach (var state in Sink.CanonicalStateChanges.GroupBy(change => change.DeviceSourceId)) text.AppendLine($"state {state.Last().State} raw {state.Last().RawVendorPayload}");
        foreach (var response in Host.Responses) text.AppendLine($"response {response}");
        text.AppendLine("--- simulator ---").AppendJoin('\n', Coordinator.Output.TakeLast(20)).AppendLine();
        text.AppendLine("--- adapter ---").AppendJoin('\n', _adapter?.Output.TakeLast(40) ?? []);
        return text.ToString();
    }

    public async ValueTask DisposeAsync()
    {
        if (_adapter is not null) await _adapter.DisposeAsync();
        if (Host is not null) await Host.DisposeAsync();
        if (Coordinator is not null) await Coordinator.DisposeAsync();
    }
}
