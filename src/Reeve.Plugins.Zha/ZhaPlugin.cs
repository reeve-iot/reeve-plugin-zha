using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Reeve.Adapters.Protocol;
using Reeve.Adapters.Zha.Contracts;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Actions;
using Reeve.PluginAbstractions.Diagnostics;
using Reeve.PluginAbstractions.Repairs;

namespace Reeve.Plugins.Zha;

public sealed partial class ZhaPlugin : IInputPlugin, IPluginDiagnostics, IAdapterTelemetryIngestor, IInstanceActionFlowProvider
{
    public const string AdapterWorkloadId = "zha-adapter";
    public const string IdPrefixField = "AdapterInstanceId";

    internal static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(45);
    internal static readonly TimeSpan InterviewTimeout = TimeSpan.FromSeconds(150);
    internal static readonly TimeSpan NewNetworkTimeout = TimeSpan.FromSeconds(150);
    internal const string CoordinatorIssue = "zha.coordinator";

    private readonly string _prefix;
    private readonly IPluginHostServices _host;
    private readonly ILogger _logger;
    private readonly IWorkloadCommandSender? _sender;
    private readonly ConcurrentDictionary<string, Tracked> _devices = new(StringComparer.Ordinal);
    private volatile CoordinatorReport? _coordinator;

    public ZhaPlugin(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host)
    {
        InstanceId = instanceId;
        _host = host;
        _logger = host.Logger;
        _prefix = config.TryGetValue(IdPrefixField, out var prefix) && !string.IsNullOrWhiteSpace(prefix) ? prefix : "default";
        if (_prefix.Contains(':')) throw new ArgumentException("The device id prefix must not contain a colon.", nameof(config));
        _sender = host.TryGet<IWorkloadCommandSender>();
        if (_sender is null)
        {
            _logger.LogWarning("[Zha:{InstanceId}] the permission workloads.command is not granted; Zigbee devices cannot be controlled or paired", instanceId);
        }
    }

    public Guid InstanceId { get; }

    internal TimeProvider Time { get; init; } = TimeProvider.System;

    public bool SupportsTypedCommands => true;

    public bool SupportsRedescribe => true;

    public IReadOnlyCollection<IInstanceActionFlow> InstanceActionFlows => [new PairDeviceFlow(this), new RemoveDeviceFlow(this), new NewNetworkFlow(this)];

    internal IReadOnlyList<(string Ieee, string Name)> KnownDevices =>
        [.. _devices.Values.Where(tracked => tracked.Part is null).Select(tracked => (tracked.Profile.Device.Ieee, tracked.Profile.Description.FriendlyName)).OrderBy(device => device.FriendlyName, StringComparer.CurrentCulture)];

    public Task StartAsync(CancellationToken cancellationToken)
    {
        StartWatchingSession();
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => StopWatchingSessionAsync();

    public async ValueTask DisposeAsync() => await StopWatchingSessionAsync();

    public Task TriggerResyncAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task SendDeviceCommandAsync(string deviceSourceId, string commandName, string payloadJson, CancellationToken cancellationToken) =>
        throw new NotSupportedException("The Zigbee plugin takes typed device commands only.");

    public async Task SendDeviceCommandAsync(string deviceSourceId, DeviceCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (!_devices.TryGetValue(deviceSourceId, out var tracked))
        {
            throw new KeyNotFoundException($"The Zigbee adapter does not describe the device '{deviceSourceId}'. The command was not sent.");
        }

        var translated = ZhaCommandTranslator.Translate(command, tracked.Profile);
        var reply = await SendAsync(ZhaCommandKinds.Device, JsonSerializer.Serialize(translated, ZhaPluginJson.Default.ZhaDeviceCommand), CommandTimeout, cancellationToken);
        if (reply.Success) return;
        throw reply.ErrorCode == ZhaErrorCodes.DeviceTimeout ? new TimeoutException(reply.Message) : new InvalidOperationException(reply.Message);
    }

    internal Task<AdapterReply> ControlAsync(ZhaControl control, TimeSpan timeout, CancellationToken cancellationToken) =>
        SendAsync(ZhaCommandKinds.Control, JsonSerializer.Serialize(control, ZhaPluginJson.Default.ZhaControl), timeout, cancellationToken);

    private async Task<AdapterReply> SendAsync(string kind, string payload, TimeSpan timeout, CancellationToken cancellationToken)
    {
        if (_sender is null) return new AdapterReply(false, null, "The permission workloads.command is not granted to the Zigbee plugin.", null);

        var result = await _sender.SendAdapterCommandAndAwaitAsync(
            AdapterWorkloadId, new AdapterCommand(kind, Guid.NewGuid(), payload), timeout, cancellationToken);
        RecordSession(result.Outcome);
        return result switch
        {
            { Outcome: WorkloadCommandAwaitOutcome.Completed, Response: { } response } => new AdapterReply(
                response.Success, response.ErrorCode, response.ErrorMessage ?? response.ErrorCode ?? "The Zigbee adapter gave no reason.", response.PayloadJson),
            { Outcome: WorkloadCommandAwaitOutcome.NoTarget } => new AdapterReply(false, null, "No Zigbee adapter workload is deployed for this plugin instance.", null),
            { Outcome: WorkloadCommandAwaitOutcome.NoSession } => new AdapterReply(false, null, "The Zigbee adapter has no session with Reeve. It is offline or still starting.", null),
            { Outcome: WorkloadCommandAwaitOutcome.Timeout } => new AdapterReply(false, ZhaErrorCodes.DeviceTimeout, "The Zigbee adapter did not answer in time. The command may still have been carried out.", null),
            _ => new AdapterReply(false, null, "The session of the Zigbee adapter failed. The command may still have been carried out.", null),
        };
    }

    public async ValueTask<RedescribeResult> RedescribeDeviceAsync(string sourceId, RedescribeOptions options, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (_sender is not null && await _sender.GetSessionOwnershipAsync(AdapterWorkloadId, ct) == WorkloadSessionOwnership.Remote)
        {
            return new RedescribeResult.NotOwner();
        }
        if (!_devices.TryGetValue(sourceId, out var tracked)) return new RedescribeResult.Unreachable($"The Zigbee network has no device '{sourceId}'.");
        if (!options.Interview) return new RedescribeResult.Described([tracked.Profile.Description], [], []);

        var reply = await ControlAsync(new ZhaControl(ZhaControlActions.Interview, Ieee: tracked.Profile.Device.Ieee), InterviewTimeout, ct);
        if (reply is { Success: true, PayloadJson: { } payload }
            && JsonSerializer.Deserialize(payload, ZhaPluginJson.Default.ZhaDevice) is { } device)
        {
            Track(device);
            return new RedescribeResult.Described([_devices[sourceId].Profile.Description], [], []);
        }
        return reply.ErrorCode is ZhaErrorCodes.DeviceTimeout or ZhaErrorCodes.UnknownDevice
            ? new RedescribeResult.Unreachable(reply.Message)
            : new RedescribeResult.NotSupported(reply.Message);
    }

    public async Task IngestDiscoveredDeviceAsync(DiscoveredDeviceMessage message, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (ReadDevice(message) is not { } device) return;
        var known = _devices.TryGetValue(SourceIdOf(device.Ieee), out var before) ? before.Whole.Traits : null;
        foreach (var tracked in Track(device))
        {
            await _host.DeviceEvents.DeviceDiscoveredAsync(tracked.Profile.Description, cancellationToken);
            if (known is not null && !SameTraits(known, device.Traits)) await PublishStateAsync(tracked, cancellationToken);
        }
    }

    public async Task IngestDeviceStateAsync(DeviceStateMessage message, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (ReadFlag(message, ZhaTelemetryKeys.CoordinatorReady) is { } ready)
        {
            await ReportCoordinatorAsync(new CoordinatorReport(ready, ReadText(message, ZhaTelemetryKeys.CoordinatorError), ReadText(message, ZhaTelemetryKeys.CoordinatorProblem)), cancellationToken);
            foreach (var missing in MissingFrom(message))
            {
                missing.Online = false;
                await _host.DeviceEvents.DeviceAvailabilityChangedAsync(missing.Profile.Description.SourceId, false, cancellationToken);
            }
            return;
        }

        var parts = PartsOf(message);
        if (parts.Count == 0) return;
        if (ReadFlag(message, ZhaTelemetryKeys.Removed) is { } requested)
        {
            foreach (var part in parts) await ForgetAsync(part.Profile.Description.SourceId, requested, cancellationToken);
            return;
        }
        if (ReadText(message, ZhaTelemetryKeys.Event) is { } received)
        {
            await PublishEventAsync(parts[0], received, message.Timestamp, cancellationToken);
            return;
        }
        var reachable = ReadFlag(message, ZhaTelemetryKeys.Reachable);
        var readings = ReadReadings(message);
        foreach (var part in parts)
        {
            if (reachable is { } online)
            {
                part.Online = online;
                await _host.DeviceEvents.DeviceAvailabilityChangedAsync(part.Profile.Description.SourceId, online, cancellationToken);
            }
            if (readings is null) continue;
            part.Readings = readings;
            part.ReadAt = message.Timestamp;
            await PublishStateAsync(part, cancellationToken);
        }
    }

    private List<Tracked> PartsOf(DeviceStateMessage message)
    {
        var ieee = message.ExternalId[(message.ExternalId.LastIndexOf(':') + 1)..];
        return [.. _devices.Values.Where(tracked => tracked.Whole.Ieee == ieee).OrderBy(tracked => tracked.Part ?? 0)];
    }

    private List<Tracked> MissingFrom(DeviceStateMessage message)
    {
        if (ReadText(message, ZhaTelemetryKeys.KnownDevices) is not { } text) return [];
        var known = text.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
        return [.. _devices.Values.Where(tracked => tracked.Online != false && !known.Contains(tracked.Whole.Ieee))];
    }

    private async Task PublishStateAsync(Tracked tracked, CancellationToken cancellationToken)
    {
        if (tracked.Readings is not { } readings) return;
        var (state, json) = tracked.Profile.Read(readings, tracked.Online ?? true, tracked.ReadAt);
        if (state is not null) await _host.DeviceEvents.DeviceStateChangedAsync(state.SourceId, state, json, cancellationToken);
    }

    private static bool SameTraits(IReadOnlyDictionary<string, double> one, IReadOnlyDictionary<string, double> other) =>
        one.Count == other.Count && one.All(trait => other.TryGetValue(trait.Key, out var value) && value.Equals(trait.Value));

    private async Task PublishEventAsync(Tracked tracked, string payload, DateTimeOffset? at, CancellationToken cancellationToken)
    {
        if (JsonSerializer.Deserialize(payload, ZhaPluginJson.Default.ZhaRemoteEvent) is not { } received) return;
        var (type, content) = ZhaRemote.EventOf(tracked.Profile.Device, received, tracked.HeldButton);
        tracked.HeldButton = type == DeviceEventTypeTokens.ButtonHold ? content.ButtonIndex : null;
        await _host.DeviceEvents.DeviceEventOccurredAsync(
            tracked.Profile.Description.SourceId,
            new DeviceEventOccurredEvent(Guid.Empty, type, content, at ?? Time.GetUtcNow()),
            payload, at, cancellationToken);
    }

    private async Task ForgetAsync(string sourceId, bool requested, CancellationToken cancellationToken)
    {
        if (requested)
        {
            _devices.TryRemove(sourceId, out _);
            await _host.DeviceEvents.DeviceRemovedAsync(sourceId, cancellationToken);
            return;
        }
        if (_devices.TryGetValue(sourceId, out var tracked)) tracked.Online = false;
        await _host.DeviceEvents.DeviceAvailabilityChangedAsync(sourceId, false, cancellationToken);
    }

    private async Task ReportCoordinatorAsync(CoordinatorReport report, CancellationToken cancellationToken)
    {
        _coordinator = report;
        _session = WorkloadSessionOwnership.Local;
        await ReportIssueAsync(report, cancellationToken);
        if (report.Ready) return;
        foreach (var (sourceId, tracked) in _devices)
        {
            tracked.Online = false;
            await _host.DeviceEvents.DeviceAvailabilityChangedAsync(sourceId, false, cancellationToken);
        }
    }

    private Task ReportIssueAsync(CoordinatorReport report, CancellationToken cancellationToken) => report.Problem is { } problem
        ? _host.IssueRegistry.RaiseIssueAsync(CoordinatorIssue, IssueSeverity.Error, report.Error ?? "The Zigbee coordinator is not available.", FixHint(problem), null, null, cancellationToken)
        : report.Ready ? _host.IssueRegistry.ClearIssueAsync(CoordinatorIssue, cancellationToken) : Task.CompletedTask;

    private static string FixHint(string problem) => problem switch
    {
        ZhaCoordinatorProblems.NetworkLost => "Connect the former coordinator, or enter a new network key and run the action \"Start a new Zigbee network\".",
        ZhaCoordinatorProblems.NetworkKey => "Enter the former network key in the parameters of the Zigbee adapter. For a new network, enter a new one and run the action \"Start a new Zigbee network\".",
        ZhaCoordinatorProblems.FrameCounter => "Wait until the counter has passed its former value, or start a new Zigbee network with a new network key.",
        ZhaCoordinatorProblems.ChangedKey => "Erase the network with the coordinator's own tool, enter a new network key and run the action \"Start a new Zigbee network\".",
        ZhaCoordinatorProblems.ForeignNetwork => "Enter the key of the network the coordinator runs, or connect another coordinator.",
        _ => "Restore the volume of the Zigbee adapter from a copy.",
    };

    private List<Tracked> Track(ZhaDevice device)
    {
        var sourceId = SourceIdOf(device.Ieee);
        var parts = ZhaDevices.PartsOf(device).Select(part =>
        {
            var id = part.Endpoint is { } endpoint ? $"{sourceId}_ep{endpoint}" : sourceId;
            var name = part.Endpoint is { } number ? $"{ZhaDevices.NameOf(device)} ({number})" : null;
            var profile = ZhaDeviceProfile.Of(part.Device, id, name);
            return _devices.AddOrUpdate(id, _ => new Tracked(profile, device, part.Endpoint), (_, tracked) =>
            {
                tracked.Profile = profile;
                tracked.Whole = device;
                return tracked;
            });
        }).ToList();
        return parts;
    }

    private string SourceIdOf(string externalId) => ZhaExternalIds.Of(_prefix, externalId[(externalId.LastIndexOf(':') + 1)..]);

    private static ZhaDevice? ReadDevice(DiscoveredDeviceMessage message) =>
        message.Metadata is not null && message.Metadata.TryGetValue(ZhaMetadataKeys.Device, out var value) && TextOf(value) is { } json
            ? JsonSerializer.Deserialize(json, ZhaPluginJson.Default.ZhaDevice)
            : null;

    private static Dictionary<string, double>? ReadReadings(DeviceStateMessage message) =>
        ReadText(message, ZhaTelemetryKeys.Readings) is { } json
            ? JsonSerializer.Deserialize(json, ZhaPluginJson.Default.DictionaryStringDouble)
            : null;

    private static string? ReadText(DeviceStateMessage message, string key) =>
        message.Telemetry.TryGetValue(key, out var value) ? TextOf(value) : null;

    private static string? TextOf(object? value) => value switch
    {
        string text => text,
        JsonElement { ValueKind: JsonValueKind.String } element => element.GetString(),
        _ => null,
    };

    private static bool? ReadFlag(DeviceStateMessage message, string key) =>
        message.Telemetry.TryGetValue(key, out var value)
            ? value switch
            {
                bool flag => flag,
                JsonElement { ValueKind: JsonValueKind.True } => true,
                JsonElement { ValueKind: JsonValueKind.False } => false,
                _ => null,
            }
            : null;

    public PluginHealthReport GetHealth()
    {
        var (status, message) = (Sender: _sender, Session: _session, Coordinator: _coordinator) switch
        {
            { Sender: null } => (PluginHealthStatus.Degraded, "The permission workloads.command is not granted, so Zigbee devices cannot be controlled."),
            { Session: WorkloadSessionOwnership.NoSession or WorkloadSessionOwnership.NoTarget } =>
                (PluginHealthStatus.Unknown, "The Zigbee adapter is not connected to Reeve, so the state of its coordinator is not known."),
            { Session: WorkloadSessionOwnership.Remote } =>
                (PluginHealthStatus.Unknown, "Another backend replica holds the session of the Zigbee adapter and reports its coordinator."),
            { Coordinator: null } => (PluginHealthStatus.Unknown, "Waiting for the Zigbee adapter to report its coordinator."),
            { Coordinator: { Ready: false } report } => (PluginHealthStatus.Unhealthy, $"The Zigbee coordinator is not available. {report.Error}"),
            { Coordinator: { Error: { } notice } } => (PluginHealthStatus.Degraded, notice),
            _ => (PluginHealthStatus.Healthy, "The Zigbee coordinator is connected."),
        };
        return new PluginHealthReport(status, message, Time.GetUtcNow());
    }

    public Task<IReadOnlyDictionary<string, object?>> CollectAsync(CancellationToken ct) =>
        Task.FromResult<IReadOnlyDictionary<string, object?>>(new Dictionary<string, object?>
        {
            ["adapterOnline"] = _session is WorkloadSessionOwnership.Local or WorkloadSessionOwnership.Remote,
            ["coordinatorReady"] = _coordinator?.Ready,
            ["deviceIdPrefix"] = _prefix,
            ["knownDeviceCount"] = KnownDevices.Count,
            ["commandPermissionGranted"] = _sender is not null,
        });

    internal sealed record AdapterReply(bool Success, string? ErrorCode, string Message, string? PayloadJson);

    private sealed record CoordinatorReport(bool Ready, string? Error, string? Problem);

    private sealed class Tracked(ZhaDeviceProfile profile, ZhaDevice whole, int? part)
    {
        public ZhaDevice Whole { get; set; } = whole;

        public int? Part { get; } = part;

        public ZhaDeviceProfile Profile { get; set; } = profile;

        public Dictionary<string, double>? Readings { get; set; }

        public DateTimeOffset? ReadAt { get; set; }

        public bool? Online { get; set; }

        public int? HeldButton { get; set; }
    }
}
