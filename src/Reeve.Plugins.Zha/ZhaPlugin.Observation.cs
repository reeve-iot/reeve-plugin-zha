using System.Collections.Frozen;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Reeve.Adapters.Protocol;
using Reeve.Adapters.Protocol.Session;
using Reeve.Adapters.Zha.Contracts;
using Reeve.PluginAbstractions;

namespace Reeve.Plugins.Zha;

public sealed partial class ZhaPlugin : IAdapterObservationConsumer, IAdapterObservationCheckpointSource
{
    private const int CheckpointVersion = 1;
    private const string SnapshotFrame = "snapshot";

    private readonly Lock _observationGate = new();
    private bool _incomplete;
    private int _gaps;

    public IReadOnlySet<string> ObservedDataKinds { get; } = FrozenSet<string>.Empty;

    public ObservedTelemetry ObservedTelemetry => ObservedTelemetry.State | ObservedTelemetry.Discovered | ObservedTelemetry.Snapshot;

    public ValueTask ObserveAsync(AdapterObservation observation, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(observation);
        switch (observation.FrameKind)
        {
            case SessionDataKinds.Discovered when JsonSerializer.Deserialize(observation.PayloadJson, ZhaPluginJson.Default.DiscoveredDeviceMessage) is { } device:
                Observe(device);
                break;
            case SessionDataKinds.State when JsonSerializer.Deserialize(observation.PayloadJson, ZhaPluginJson.Default.DeviceStateMessage) is { } state:
                Observe(state);
                break;
            case SnapshotFrame when JsonSerializer.Deserialize(observation.PayloadJson, ZhaPluginJson.Default.SnapshotPayload) is { } snapshot:
                foreach (var device in snapshot.Devices) Observe(device);
                foreach (var state in snapshot.States) Observe(state);
                break;
        }
        return ValueTask.CompletedTask;
    }

    private void Observe(DiscoveredDeviceMessage message)
    {
        if (ReadDevice(message) is { } device) Track(device);
    }

    private void Observe(DeviceStateMessage message)
    {
        foreach (var missing in MissingFrom(message)) missing.Online = false;
        foreach (var tracked in PartsOf(message))
        {
            if (ReadFlag(message, ZhaTelemetryKeys.Removed) is { } requested)
            {
                tracked.Online = false;
                if (requested) _devices.TryRemove(tracked.Profile.Description.SourceId, out _);
            }
            if (ReadFlag(message, ZhaTelemetryKeys.Reachable) is { } reachable) tracked.Online = reachable;
            if (ReadReadings(message) is not { } readings) continue;
            tracked.Readings = readings;
            tracked.ReadAt = message.Timestamp;
        }
    }

    public ValueTask OnObservationGapAsync(AdapterObservationGap gap, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(gap);
        lock (_observationGate)
        {
            _incomplete = true;
            _gaps++;
        }
        _logger.LogWarning("[Zha:{InstanceId}] observations of the adapter may be missing ({Reason}); this replica claims no complete view until it is given one",
            InstanceId, gap.Reason);
        return ValueTask.CompletedTask;
    }

    public ValueTask<AdapterObservationCheckpoint?> CreateCheckpointAsync(WorkloadInstanceRef instance, CancellationToken ct)
    {
        bool incomplete;
        lock (_observationGate) incomplete = _incomplete;
        if (_devices.IsEmpty) return ValueTask.FromResult<AdapterObservationCheckpoint?>(null);

        var checkpoint = new ZhaCheckpoint(CheckpointVersion, _devices.Where(entry => entry.Value.Part is null).ToDictionary(
            entry => entry.Key, entry => new ZhaObservedDevice(entry.Value.Whole, entry.Value.Readings ?? []), StringComparer.Ordinal));
        return ValueTask.FromResult<AdapterObservationCheckpoint?>(
            new AdapterObservationCheckpoint(JsonSerializer.Serialize(checkpoint, ZhaPluginJson.Default.ZhaCheckpoint), !incomplete));
    }

    public ValueTask RestoreCheckpointAsync(WorkloadInstanceRef instance, string checkpointJson, CancellationToken ct)
    {
        var checkpoint = JsonSerializer.Deserialize(checkpointJson, ZhaPluginJson.Default.ZhaCheckpoint)
            ?? throw new JsonException("The observation checkpoint is empty.");
        if (checkpoint.Version != CheckpointVersion) throw new JsonException($"The observation checkpoint has the unknown version {checkpoint.Version}.");

        int gaps;
        lock (_observationGate)
        {
            _incomplete = true;
            gaps = _gaps;
        }
        foreach (var observed in checkpoint.Devices.Values)
        {
            foreach (var tracked in Track(observed.Device).Where(_ => observed.Readings.Count > 0)) tracked.Readings = observed.Readings;
        }
        var kept = checkpoint.Devices.Values.Select(observed => observed.Device.Ieee).ToHashSet(StringComparer.Ordinal);
        foreach (var gone in _devices.Where(entry => !kept.Contains(entry.Value.Whole.Ieee)).Select(entry => entry.Key).ToList()) _devices.TryRemove(gone, out _);
        lock (_observationGate)
        {
            if (_gaps == gaps) _incomplete = false;
        }
        return ValueTask.CompletedTask;
    }
}
