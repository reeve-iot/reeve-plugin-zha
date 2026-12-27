using System.Collections.Concurrent;
using Reeve.Adapters.Protocol;
using Reeve.Adapters.Protocol.MockGateway;
using Reeve.Adapters.Protocol.Session;
using Reeve.PluginAbstractions;
using Reeve.PluginAuthoring.TestKit;
using Reeve.Adapters.Zha.TestSupport;

namespace Reeve.Adapters.Zha.SimulatorTests;

public sealed class ReeveHost : IWorkloadCommandSender, IAsyncDisposable
{
    private const string AdapterWorkloadId = "zha-adapter";

    private readonly KestrelMockGateway _gateway;
    private readonly PluginHarness _harness = new();
    private readonly CancellationTokenSource _stopping = new();
    private readonly ConcurrentDictionary<Guid, TaskCompletionSource<AdapterCommandResponse>> _awaited = new();
    private readonly ConcurrentQueue<AdapterCommandResponse> _responses = new();
    private readonly Action _changed;
    private readonly SemaphoreSlim _recorded = new(0);
    private Task _delivery = Task.CompletedTask;

    private ReeveHost(KestrelMockGateway gateway, Action changed)
    {
        _gateway = gateway;
        _changed = changed;
    }

    public FakePluginHostServices Services { get; } = new();

    public IReevePlugin Plugin { get; private set; } = null!;

    public IInputPlugin Input => (IInputPlugin)Plugin;

    public Uri GatewayUrl => _gateway.GatewayUrl;

    public GatewayFrameRecorder Frames => _gateway.Recorder;

    public IReadOnlyList<AdapterCommandResponse> Responses => _responses.ToArray();

    public static async Task<ReeveHost> StartAsync(Guid workloadInstanceId, Action changed, CancellationToken cancellationToken)
    {
        ReeveHost? host = null;
        var frames = new GatewayFrameSignal(() => host!._recorded.Release());
        var gateway = await KestrelMockGateway.StartAsync(new MockGatewayOptions { ExpectedInstanceId = workloadInstanceId }, frames.Timestamp);
        host = new ReeveHost(gateway, changed);
        frames.Observe(gateway.Recorder);
        host.Services.With<IWorkloadCommandSender>(host);
        host.Plugin = await host._harness.StartAsync(
            BuildOutput.PluginAssembly, new Dictionary<string, string> { ["AdapterInstanceId"] = "default" }, host.Services, cancellationToken: cancellationToken);
        host._delivery = host.DeliverFramesAsync(host._stopping.Token);
        return host;
    }

    public Task DropSessionAsync() => _gateway.ForceDisconnectAsync();

    public async ValueTask<WorkloadCommandDispatch> SendAdapterCommandAsync(string workloadId, AdapterCommand command, CancellationToken ct = default)
    {
        if (workloadId != AdapterWorkloadId) return WorkloadCommandDispatch.NoTarget;
        await _gateway.SendCommandAsync(command, ct);
        return new WorkloadCommandDispatch(WorkloadCommandDispatchOutcome.Delivered, 1, 1, 0);
    }

    public async Task<WorkloadCommandAwaitResult> SendAdapterCommandAndAwaitAsync(
        string workloadId, AdapterCommand command, TimeSpan timeout, CancellationToken ct = default)
    {
        if (workloadId != AdapterWorkloadId) return WorkloadCommandAwaitResult.NoTarget;
        var response = _awaited[command.CorrelationId] = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await _gateway.SendCommandAsync(command, ct);
        try
        {
            return WorkloadCommandAwaitResult.Completed(await response.Task.WaitAsync(timeout, ct));
        }
        catch (TimeoutException)
        {
            return WorkloadCommandAwaitResult.Timeout;
        }
    }

    public ValueTask<WorkloadSessionOwnership> GetSessionOwnershipAsync(string workloadId, CancellationToken ct = default) =>
        ValueTask.FromResult(WorkloadSessionOwnership.Local);

    private async Task DeliverFramesAsync(CancellationToken cancellationToken)
    {
        var ingestor = (IAdapterTelemetryIngestor)Plugin;
        var delivered = 0;
        try
        {
            while (true)
            {
                await _recorded.WaitAsync(cancellationToken);
                var frames = Frames.Frames;
                for (; delivered < frames.Count; delivered++)
                {
                    await DeliverAsync(ingestor, frames[delivered].Envelope, cancellationToken);
                    _changed();
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    private async Task DeliverAsync(IAdapterTelemetryIngestor ingestor, SessionEnvelope frame, CancellationToken cancellationToken)
    {
        switch (frame.Type)
        {
            case SessionFrameType.Snapshot:
                var snapshot = Read<SnapshotPayload>(frame);
                foreach (var device in snapshot.Devices) await ingestor.IngestDiscoveredDeviceAsync(device, cancellationToken);
                foreach (var state in snapshot.States) await ingestor.IngestDeviceStateAsync(state, cancellationToken);
                break;
            case SessionFrameType.Data when frame.DataKind == SessionDataKinds.Discovered:
                await ingestor.IngestDiscoveredDeviceAsync(Read<DiscoveredDeviceMessage>(frame), cancellationToken);
                break;
            case SessionFrameType.Data when frame.DataKind == SessionDataKinds.State:
                await ingestor.IngestDeviceStateAsync(Read<DeviceStateMessage>(frame), cancellationToken);
                break;
            case SessionFrameType.CommandResponse:
                var response = Read<AdapterCommandResponse>(frame);
                _responses.Enqueue(response);
                if (_awaited.TryRemove(response.CorrelationId, out var awaited)) awaited.TrySetResult(response);
                break;
        }
    }

    private static T Read<T>(SessionEnvelope frame) where T : class =>
        SessionProtocol.TryReadPayload<T>(frame).Payload ?? throw new InvalidOperationException($"A {frame.Type} frame carried no {typeof(T).Name}.");

    public async ValueTask DisposeAsync()
    {
        await _stopping.CancelAsync();
        await _delivery;
        await _harness.DisposeAsync();
        await _gateway.DisposeAsync();
        Services.Dispose();
        _stopping.Dispose();
    }
}
