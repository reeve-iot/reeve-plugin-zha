using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using Reeve.Adapters.Protocol;
using Reeve.Adapters.Protocol.Session;
using Reeve.Adapters.Zha.Contracts;

namespace Reeve.Adapters.Zha;

internal interface IReevePublisher
{
    void Publish(DiscoveredDeviceMessage device);

    void Publish(DeviceStateMessage state);
}

internal sealed record CommandOutcome(string? ErrorCode = null, string? Message = null, ZhaDevice? Device = null)
{
    public static CommandOutcome Done { get; } = new();
}

internal sealed class ZigbeeNetwork(
    ZhaAdapterOptions options,
    IRadio radio,
    TraitStore traits,
    ILogger<ZigbeeNetwork> logger,
    TimeProvider time) : IDisposable
{
    internal static readonly TimeSpan CheckInterval = TimeSpan.FromMinutes(1);
    internal static readonly TimeSpan MainsSilence = TimeSpan.FromMinutes(15);
    internal static readonly TimeSpan SleepySilence = TimeSpan.FromHours(25);
    internal static readonly TimeSpan RetryPause = TimeSpan.FromMinutes(5);
    internal static readonly TimeSpan CommandTime = TimeSpan.FromSeconds(40);
    internal static readonly TimeSpan ConfirmationWait = TimeSpan.FromSeconds(10);
    internal static readonly TimeSpan InterviewWait = TimeSpan.FromMinutes(2);

    private const int ZoneStatus = 0x0002;
    private const int LongestPairing = 254;
    private const int LongestRawDatapoint = 16;

    private static readonly int[] TuyaIntroduction = [0x0004, 0x0000, 0x0001, 0x0005, 0x0007, 0xFFFE];

    private readonly ConcurrentDictionary<string, Known> _devices = new();
    private readonly ConcurrentDictionary<string, byte> _removing = new();
    private readonly ConcurrentDictionary<string, TaskCompletionSource<CommandOutcome>> _interviews = new();
    private readonly SemaphoreSlim _background = new(4, 4);
    private readonly ConcurrentDictionary<Task, byte> _work = new();
    private readonly CancellationTokenSource _stopping = new();
    private long _sequence;
    private volatile int _expected = int.MaxValue;

    public Pairing Pairing { get; } = new(time);

    public IReevePublisher? Publisher { get; set; }

    public int DeviceCount => _devices.Count;

    public void Stop()
    {
        if (!_stopping.IsCancellationRequested) _stopping.Cancel();
    }

    public void Dispose()
    {
        Stop();
        Task.WaitAll([.. _work.Keys], CancellationToken.None);
        _background.Dispose();
        _stopping.Dispose();
    }

    public void Receive(RadioEvent message)
    {
        switch (message)
        {
            case RadioDevice described:
                Describe(described.Device, described.Interviewed);
                break;
            case RadioAttributes report:
                Record(report.Ieee, report.Endpoint, report.Cluster, report.Values);
                break;
            case RadioCommand command:
                ReceiveCommand(command);
                break;
            case RadioFrame { Cluster: ZhaClusters.Tuya } frame:
                if (_devices.TryGetValue(frame.Ieee, out var sender)) ReceiveTuya(sender, frame);
                break;
            case RadioStarted started:
                _expected = started.Devices;
                if (!started.Formed) break;
                foreach (var ieee in _devices.Keys) Forget(ieee);
                break;
            case RadioSeen seen:
                if (!_devices.TryGetValue(seen.Ieee, out var device)) break;
                MarkHeard(device);
                if (!device.Description.Sleepy) RunInBackground(device, () => QueryTuyaAsync(device));
                break;
            case RadioPermit { Seconds: 0 }:
                Pairing.Closed();
                break;
            case RadioPermit:
                Pairing.Opened();
                break;
            case RadioJoined joined:
                var returned = _devices.TryGetValue(joined.Ieee, out var known);
                var hadLeft = known?.HasLeft == true;
                if (known is not null) MarkHeard(known);
                if (joined.Rejoin == true) break;
                if ((returned && !hadLeft && joined.Rejoin is null ? Pairing.Returned(joined.Ieee) : Pairing.Joined(joined.Ieee)) && known is not null)
                {
                    RunInBackground(known, () => radio.RequestAsync(new RadioRequest(0, "interview", known.Ieee), _stopping.Token));
                }
                break;
            case RadioInterviewFailed failed:
                Pairing.InterviewFailed(failed.Ieee, failed.Message);
                Complete(failed.Ieee, new CommandOutcome(ZhaErrorCodes.DeviceTimeout, $"The device did not answer: {failed.Message}."));
                break;
            case RadioLeft left:
                if (!_devices.TryGetValue(left.Ieee, out var gone)) break;
                gone.HasLeft = true;
                SetReachable(gone, false);
                break;
            case RadioRemoved removed:
                Forget(removed.Ieee);
                break;
        }
    }

    public void StatusChanged()
    {
        if (radio.Status is not { } status) return;
        if (!status.Ready)
        {
            Pairing.Interrupted($"The coordinator stopped during pairing. {status.Error}");
            foreach (var device in _devices.Values) device.Reachable = null;
        }
        Publisher?.Publish(StatusMessage(status));
    }

    public SnapshotPayload BuildSnapshot()
    {
        var known = _devices.Values.ToList();
        var states = known.Select(ReadingsMessage).OfType<DeviceStateMessage>().ToList();
        var status = radio.Status;
        if (status is { Ready: true })
        {
            states.AddRange(known.Where(device => device.Reachable is not null)
                .Select(device => ReachabilityMessage(device.Ieee, device.Reachable!.Value)));
        }
        if (status is not null)
        {
            var message = StatusMessage(status);
            if (status.Ready && known.Count >= _expected) message.Telemetry[ZhaTelemetryKeys.KnownDevices] = string.Join(' ', known.Select(device => device.Ieee));
            states.Add(message);
        }
        return new SnapshotPayload([.. known.Select(DescriptionMessage)], states);
    }

    public async Task WatchAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            await Task.Delay(CheckInterval, time, cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (radio.Status is { Ready: true }) CheckSilentDevices();
        }
    }

    internal void CheckSilentDevices()
    {
        foreach (var device in _devices.Values)
        {
            var silent = time.GetElapsedTime(device.HeardAt);
            if (device.Description.Sleepy)
            {
                if (silent > SleepySilence) SetReachable(device, false);
            }
            else if (silent > MainsSilence && time.GetElapsedTime(device.AskedAt) > RetryPause)
            {
                device.AskedAt = time.GetTimestamp();
                RunInBackground(device, () => AskAsync(device));
            }
        }
    }

    public async Task<CommandOutcome> SendAsync(ZhaDeviceCommand command, CancellationToken cancellationToken)
    {
        if (!_devices.TryGetValue(command.Ieee, out var device)) return UnknownDevice(command.Ieee);
        using var over = new CancellationTokenSource(CommandTime, time);
        using var either = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, over.Token);
        try
        {
            return await SendStepsAsync(device, command, time.GetTimestamp(), either.Token);
        }
        catch (OperationCanceledException) when (over.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            return Refusal(new RadioFailure("timeout", string.Empty));
        }
    }

    private async Task<CommandOutcome> SendStepsAsync(Known device, ZhaDeviceCommand command, long startedAt, CancellationToken cancellationToken)
    {
        await device.Commands.WaitAsync(cancellationToken);
        try
        {
            foreach (var step in command.Steps)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var within = (CommandTime - time.GetElapsedTime(startedAt)).TotalSeconds;
                if (step is { Cluster: ZhaClusters.Tuya, Attribute: { } dp, DataType: { } dataType, Values: [var value] })
                {
                    if (await SetTuyaAsync(device, step.Endpoint, dp, dataType, value, within, cancellationToken) is { } failure) return failure;
                    continue;
                }
                var request = step.Command is { } name
                    ? new RadioRequest(0, "command", device.Ieee, step.Endpoint, step.Cluster, name, step.Values, Within: within)
                    : new RadioRequest(0, "write", device.Ieee, step.Endpoint, step.Cluster, Attribute: step.Attribute, Value: step.Values.ElementAtOrDefault(0), Within: within);
                var response = await radio.RequestAsync(request, cancellationToken);
                if (response.Error is { } error) return Refusal(error);
                MarkHeard(device);
            }
        }
        finally
        {
            device.Commands.Release();
        }

        var touched = command.Steps.Where(step => Attributes.ReadAfterCommand.Contains(step.Cluster))
            .SelectMany(step => new[] { (step.Endpoint, step.Cluster), (step.Endpoint, Cluster: ZhaClusters.OnOff) })
            .Distinct().Where(target => Serves(device.Description, target.Endpoint, target.Cluster)).ToList();
        if (touched.Count > 0) RunInBackground(device, () => ReadStateAsync(device, touched));
        return CommandOutcome.Done;
    }

    public async Task<CommandOutcome> ControlAsync(ZhaControl control, CancellationToken cancellationToken) => control switch
    {
        { Action: ZhaControlActions.StartPairing, FlowId: { } flow } => await StartPairingAsync(flow, control, cancellationToken),
        { Action: ZhaControlActions.StopPairing, FlowId: { } flow } => await StopPairingAsync(flow, cancellationToken),
        { Action: ZhaControlActions.Remove, Ieee: { } ieee } => await RemoveAsync(ieee, control.Force == true, cancellationToken),
        { Action: ZhaControlActions.Interview, Ieee: { } ieee } => await InterviewAsync(ieee, cancellationToken),
        { Action: ZhaControlActions.NewNetwork } => await radio.StartNewNetworkAsync(cancellationToken) is { } refusal
            ? new CommandOutcome(ZhaErrorCodes.CoordinatorUnavailable, refusal)
            : CommandOutcome.Done,
        _ => new CommandOutcome(ZhaErrorCodes.InvalidRequest, $"The adapter cannot carry out '{control.Action}' with these values."),
    };

    private async Task<CommandOutcome> StartPairingAsync(string flow, ZhaControl control, CancellationToken cancellationToken)
    {
        if (!Pairing.TryStart(flow))
        {
            return new CommandOutcome(ZhaErrorCodes.PairingRunning, "Another pairing is running. Finish or cancel it first.");
        }

        var opened = false;
        try
        {
            var response = await radio.RequestAsync(
                new RadioRequest(0, "permit", control.Ieee, Code: control.InstallCode, Seconds: Math.Clamp(control.Seconds ?? 120, 1, LongestPairing)), cancellationToken);
            opened = response.Error is null;
            return response.Error is { } error ? Refusal(error) : CommandOutcome.Done;
        }
        finally
        {
            if (!opened)
            {
                Pairing.TryStop(flow);
                if (!_stopping.IsCancellationRequested) await radio.RequestAsync(new RadioRequest(0, "permit", Seconds: 0), _stopping.Token);
            }
        }
    }

    private async Task<CommandOutcome> StopPairingAsync(string flow, CancellationToken cancellationToken)
    {
        if (!Pairing.TryStop(flow)) return new CommandOutcome(ZhaErrorCodes.ForeignPairing, "This pairing is not running.");
        var response = await radio.RequestAsync(new RadioRequest(0, "permit", Seconds: 0), cancellationToken);
        return response.Error is { } error ? Refusal(error) : CommandOutcome.Done;
    }

    private async Task<CommandOutcome> RemoveAsync(string ieee, bool force, CancellationToken cancellationToken)
    {
        var described = _devices.ContainsKey(ieee);
        _removing[ieee] = 0;
        try
        {
            var response = await radio.RequestAsync(new RadioRequest(0, "remove", ieee, Force: force), cancellationToken);
            if (response.Error is { } error && !(force && error.Code == "unknown_device")) return Refusal(error);
            Forget(ieee);
            if (described) return CommandOutcome.Done;
            traits.Forget(ieee);
            Publisher?.Publish(Message(ieee, ZhaTelemetryKeys.Removed, true));
            return CommandOutcome.Done;
        }
        finally
        {
            _removing.TryRemove(ieee, out _);
        }
    }

    private async Task<CommandOutcome> InterviewAsync(string ieee, CancellationToken cancellationToken)
    {
        if (!_devices.ContainsKey(ieee)) return UnknownDevice(ieee);
        var finished = new TaskCompletionSource<CommandOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_interviews.TryAdd(ieee, finished))
        {
            return new CommandOutcome(ZhaErrorCodes.InvalidRequest, "The device is being interviewed already.");
        }
        try
        {
            var response = await radio.RequestAsync(new RadioRequest(0, "interview", ieee), cancellationToken);
            if (response.Error is { } error) return Refusal(error);
            return await finished.Task.WaitAsync(InterviewWait, time, cancellationToken);
        }
        catch (TimeoutException)
        {
            return new CommandOutcome(ZhaErrorCodes.DeviceTimeout, "The device did not finish its interview in time.");
        }
        finally
        {
            _interviews.TryRemove(ieee, out _);
        }
    }

    private void Describe(RadioDescription description, bool interviewed)
    {
        var device = _devices.GetOrAdd(description.Ieee, ieee => new Known(ieee, description, time.GetTimestamp()));
        device.Description = description;
        Publisher?.Publish(DescriptionMessage(device));
        if (interviewed)
        {
            MarkHeard(device);
        }
        else if (description.Sleepy && device.Heard && time.GetElapsedTime(device.HeardAt) <= SleepySilence)
        {
            SetReachable(device, true);
        }
        RunInBackground(device, async () =>
        {
            if (interviewed && TuyaEndpoint(description) is not null)
            {
                await radio.RequestAsync(new RadioRequest(0, "read", device.Ieee, description.Endpoints[0].Id, ZhaClusters.Basic, Attributes: TuyaIntroduction), _stopping.Token);
            }
            if (interviewed || !description.Sleepy) await LearnTraitsAsync(device);
            if (interviewed)
            {
                Pairing.Interviewed(device.Ieee, description.Model);
                Complete(device.Ieee, new CommandOutcome(Device: Build(device)));
            }
            if (interviewed || !description.Sleepy) await ReadStateAsync(device, StateClusters(description));
            if (interviewed || !description.Sleepy) await QueryTuyaAsync(device);
        });
    }

    private static List<(int Endpoint, int Cluster)> StateClusters(RadioDescription description) =>
        [.. description.Endpoints.SelectMany(endpoint => endpoint.Inputs.Where(Attributes.State.ContainsKey).Select(cluster => (endpoint.Id, cluster)))];

    private async Task LearnTraitsAsync(Known device)
    {
        device.TraitsAskedAt = time.GetTimestamp();
        var learned = false;
        foreach (var (endpoint, cluster) in MissingTraits(device))
        {
            var expected = Attributes.Traits[cluster];
            var response = await radio.RequestAsync(
                new RadioRequest(0, "read", device.Ieee, endpoint, cluster, Attributes: [.. expected.Keys]), _stopping.Token);
            if (response.Values is not { } answered)
            {
                logger.LogWarning("Device {Ieee} did not describe cluster {Cluster:x4}: {Reason}", device.Ieee, cluster, response.Error?.Message);
                continue;
            }
            traits.Learn(device.Ieee, endpoint, cluster, expected
                .Select(entry => (Key: ZhaAttributeKey.Of(endpoint, cluster, entry.Key), Value: answered.GetValueOrDefault(entry.Key) ?? entry.Value))
                .Where(entry => entry.Value is not null)
                .Select(entry => KeyValuePair.Create(entry.Key, entry.Value!.Value)));
            learned = true;
        }
        if (learned) Publisher?.Publish(DescriptionMessage(device));
    }

    private List<(int Endpoint, int Cluster)> MissingTraits(Known device) =>
        [.. device.Description.Endpoints.SelectMany(endpoint => endpoint.Inputs
            .Where(cluster => Attributes.Traits.ContainsKey(cluster) && !traits.Knows(device.Ieee, endpoint.Id, cluster))
            .Select(cluster => (endpoint.Id, cluster)))];

    private async Task ReadStateAsync(Known device, IReadOnlyList<(int Endpoint, int Cluster)> targets)
    {
        foreach (var (endpoint, cluster) in targets)
        {
            var response = await radio.RequestAsync(
                new RadioRequest(0, "read", device.Ieee, endpoint, cluster, Attributes: Attributes.State[cluster]), _stopping.Token);
            if (response.Error is { Code: "timeout" or "undelivered" })
            {
                if (!device.Description.Sleepy) SetReachable(device, false);
                return;
            }
        }
    }

    private async Task AskAsync(Known device)
    {
        if (device.Description.Endpoints.FirstOrDefault(endpoint => endpoint.Inputs.Contains(ZhaClusters.Basic)) is not { } endpoint) return;
        var response = await radio.RequestAsync(
            new RadioRequest(0, "read", device.Ieee, endpoint.Id, ZhaClusters.Basic, Attributes: [0x0000]), _stopping.Token);
        if (response.Error is null or { Code: "refused" }) MarkHeard(device);
        else if (response.Error.Code is "timeout" or "undelivered") SetReachable(device, false);
    }

    private static int? TuyaEndpoint(RadioDescription description) =>
        description.Endpoints.FirstOrDefault(endpoint => endpoint.Inputs.Contains(ZhaClusters.Tuya))?.Id;

    private async Task QueryTuyaAsync(Known device)
    {
        if (TuyaModels.Of(device.Description.Manufacturer) is not { Query: true } || TuyaEndpoint(device.Description) is not { } endpoint) return;
        var response = await SendTuyaAsync(device, endpoint, TuyaFrames.Query, [], _stopping.Token);
        if (response.Error is { Code: "timeout" or "undelivered" } && !device.Description.Sleepy) SetReachable(device, false);
    }

    private Task<RadioResponse> SendTuyaAsync(Known device, int endpoint, int command, byte[] payload, CancellationToken cancellationToken, double? within = null) =>
        radio.RequestAsync(new RadioRequest(0, "send", device.Ieee, endpoint, ZhaClusters.Tuya, Command: command, Payload: Convert.ToHexStringLower(payload), Within: within), cancellationToken);

    private async Task<CommandOutcome?> SetTuyaAsync(Known device, int endpoint, int dp, int dataType, double value, double within, CancellationToken cancellationToken)
    {
        var confirmed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        device.Expected = new Expectation(dp, value, confirmed);
        try
        {
            var payload = TuyaFrames.Set(device.NextSequence(), dp, dataType, value);
            var response = await SendTuyaAsync(device, endpoint, TuyaFrames.Request, payload, cancellationToken, within);
            if (response.Error is { } error) return Refusal(error);
            await confirmed.Task.WaitAsync(ConfirmationWait, time, cancellationToken);
            return null;
        }
        catch (TimeoutException)
        {
            return Refusal(new RadioFailure("timeout", string.Empty));
        }
        catch (Exception ex) when (ex is OverflowException or ArgumentOutOfRangeException)
        {
            return new CommandOutcome(ZhaErrorCodes.InvalidRequest, $"Datapoint {dp} cannot be set to {value}.");
        }
        finally
        {
            device.Expected = null;
        }
    }

    private void ReceiveTuya(Known device, RadioFrame frame)
    {
        MarkHeard(device);
        var payload = Convert.FromHexString(frame.Payload);
        if (TuyaFrames.IsReport(frame.Command))
        {
            if (TuyaFrames.Read(payload) is { } reports) RecordTuya(device, frame.Endpoint, reports);
            else logger.LogWarning("Device {Ieee} sent datapoints that cannot be read: {Payload}", device.Ieee, frame.Payload);
        }
        else if (frame.Command == TuyaFrames.Time && TuyaModels.Of(device.Description.Manufacturer)?.Clock is { } epoch)
        {
            var answer = TuyaFrames.TimeAnswer(time.GetUtcNow(), TimeZoneInfo.FindSystemTimeZoneById(options.TimeZone), epoch);
            RunInBackground(device, () => SendTuyaAsync(device, frame.Endpoint, TuyaFrames.Time, answer, _stopping.Token));
        }
        else if (frame.Command == TuyaFrames.Connection && payload.Length >= 2)
        {
            RunInBackground(device, () => SendTuyaAsync(device, frame.Endpoint, TuyaFrames.Connection, TuyaFrames.ConnectionAnswer(payload), _stopping.Token));
        }
    }

    private void RecordTuya(Known device, int endpoint, IReadOnlyList<TuyaReport> reports)
    {
        var unknown = TuyaModels.Of(device.Description.Manufacturer) is null;
        lock (device.Readings)
        {
            foreach (var report in reports)
            {
                if (unknown && device.Unknown.Add(report.Dp) && logger.IsEnabled(LogLevel.Information))
                {
                    logger.LogInformation("Device {Ieee} of {Manufacturer} is not in the table of Tuya models. Its datapoint {Dp} has type {Type} and value {Value}",
                        device.Ieee, device.Description.Manufacturer, report.Dp, report.DataType, report.Number?.ToString(CultureInfo.InvariantCulture) ?? Convert.ToHexStringLower(report.Data));
                }
                if (report.Number is { } number)
                {
                    device.Readings[ZhaAttributeKey.Of(endpoint, ZhaClusters.Tuya, report.Dp)] = number;
                }
                else if (report is { DataType: TuyaFrames.Raw, Data.Length: <= LongestRawDatapoint })
                {
                    for (var position = 0; position < report.Data.Length; position++)
                    {
                        device.Readings[ZhaAttributeKey.OfByte(endpoint, ZhaClusters.Tuya, report.Dp, position)] = report.Data[position];
                    }
                }
            }
        }
        if (ReadingsMessage(device) is { } message) Publisher?.Publish(message);
        if (device.Expected is { } expected && reports.Any(report => report.Dp == expected.Dp && report.Number == expected.Value)) expected.Confirmed.TrySetResult();
    }

    private void Record(string ieee, int endpoint, int cluster, IReadOnlyDictionary<int, double?> values)
    {
        if (!_devices.TryGetValue(ieee, out var device)) return;
        lock (device.Readings)
        {
            foreach (var (attribute, value) in values)
            {
                var key = ZhaAttributeKey.Of(endpoint, cluster, attribute);
                if (value is { } number) device.Readings[key] = number;
                else device.Readings.Remove(key);
            }
        }
        MarkHeard(device);
        if (ReadingsMessage(device) is { } message) Publisher?.Publish(message);
    }

    private void ReceiveCommand(RadioCommand command)
    {
        if (!_devices.TryGetValue(command.Ieee, out var device)) return;
        if (command is { FromServer: true, Cluster: ZhaClusters.IasZone, Command: 0 }
            && command.Fields.TryGetValue("zone_status", out var status))
        {
            Record(command.Ieee, command.Endpoint, command.Cluster, new Dictionary<int, double?> { [ZoneStatus] = status });
            return;
        }

        MarkHeard(device);
        if (command.FromServer || command.Cluster is not (ZhaClusters.OnOff or ZhaClusters.Level or ZhaClusters.Scenes)) return;
        var fields = command.Fields.Where(field => field.Value is not null).ToDictionary(field => field.Key, field => field.Value!.Value);
        var remote = new ZhaRemoteEvent(command.Endpoint, command.Cluster, command.Command, fields);
        Publisher?.Publish(Message(command.Ieee, ZhaTelemetryKeys.Event, JsonSerializer.Serialize(remote, ZhaAdapterJson.Default.ZhaRemoteEvent)));
    }

    private void MarkHeard(Known device)
    {
        device.HeardAt = time.GetTimestamp();
        device.Heard = true;
        device.HasLeft = false;
        SetReachable(device, true);
        if (time.GetElapsedTime(device.TraitsAskedAt) > RetryPause && MissingTraits(device).Count > 0)
        {
            device.TraitsAskedAt = time.GetTimestamp();
            RunInBackground(device, () => LearnTraitsAsync(device));
        }
    }

    private void SetReachable(Known device, bool reachable)
    {
        if (device.Reachable == reachable) return;
        device.Reachable = reachable;
        Publisher?.Publish(ReachabilityMessage(device.Ieee, reachable));
    }

    private void Forget(string ieee)
    {
        var requested = _removing.ContainsKey(ieee);
        if (!_devices.TryRemove(ieee, out _)) return;
        traits.Forget(ieee);
        Complete(ieee, UnknownDevice(ieee));
        Publisher?.Publish(Message(ieee, ZhaTelemetryKeys.Removed, requested));
    }

    private void Complete(string ieee, CommandOutcome outcome)
    {
        if (_interviews.TryGetValue(ieee, out var waiting)) waiting.TrySetResult(outcome);
    }

    internal async Task BackgroundWorkAsync()
    {
        while (!_work.IsEmpty) await Task.WhenAll(_work.Keys);
    }

    private void RunInBackground(Known device, Func<Task> work)
    {
        if (_stopping.IsCancellationRequested) return;
        var running = Task.Run(() => AttemptAsync(device, work), CancellationToken.None);
        _work[running] = 0;
        running.ContinueWith(finished => _work.TryRemove(finished, out _), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private async Task AttemptAsync(Known device, Func<Task> work)
    {
        try
        {
            await _background.WaitAsync(_stopping.Token);
            try
            {
                await work();
            }
            finally
            {
                _background.Release();
            }
        }
        catch (OperationCanceledException) when (_stopping.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Work for device {Ieee} failed", device.Ieee);
        }
    }

    private static bool Serves(RadioDescription description, int endpoint, int cluster) =>
        description.Endpoints.Any(candidate => candidate.Id == endpoint && candidate.Inputs.Contains(cluster));

    private static CommandOutcome UnknownDevice(string ieee) =>
        new(ZhaErrorCodes.UnknownDevice, $"The Zigbee network has no device {ieee}.");

    private static CommandOutcome Refusal(RadioFailure error) => error.Code switch
    {
        "refused" => new CommandOutcome(ZhaErrorCodes.DeviceRefused, $"The device refused the command: {error.Message}."),
        "timeout" => new CommandOutcome(ZhaErrorCodes.DeviceTimeout, "The device did not confirm the command in time. It may still have carried it out."),
        "undelivered" => new CommandOutcome(ZhaErrorCodes.DeviceTimeout, "The command could not be delivered to the device. It may be without power or out of range."),
        "unknown_device" => new CommandOutcome(ZhaErrorCodes.UnknownDevice, error.Message),
        "invalid" => new CommandOutcome(ZhaErrorCodes.InvalidRequest, error.Message),
        _ => new CommandOutcome(ZhaErrorCodes.CoordinatorUnavailable, error.Message),
    };

    private ZhaDevice Build(Known device) => new(
        device.Ieee, device.Description.Manufacturer, device.Description.Model, device.Description.Sleepy,
        device.Description.ZoneType, device.Description.Endpoints, traits.ValuesOf(device.Ieee));

    private DiscoveredDeviceMessage DescriptionMessage(Known device) => new(
        ZhaExternalIds.Of(options.InstanceId, device.Ieee),
        string.IsNullOrWhiteSpace(device.Description.Manufacturer) ? "Zigbee" : device.Description.Manufacturer,
        Model: device.Description.Model,
        Metadata: new Dictionary<string, object>
        {
            [ZhaMetadataKeys.Device] = JsonSerializer.Serialize(Build(device), ZhaAdapterJson.Default.ZhaDevice),
        });

    private DeviceStateMessage? ReadingsMessage(Known device)
    {
        string readings;
        lock (device.Readings)
        {
            if (device.Readings.Count == 0) return null;
            readings = JsonSerializer.Serialize(device.Readings, ZhaAdapterJson.Default.DictionaryStringDouble);
        }
        return Message(device.Ieee, ZhaTelemetryKeys.Readings, readings);
    }

    private DeviceStateMessage ReachabilityMessage(string ieee, bool reachable) => Message(ieee, ZhaTelemetryKeys.Reachable, reachable);

    private DeviceStateMessage StatusMessage(RadioStatus status)
    {
        var message = Message(ZhaExternalIds.CoordinatorSuffix, ZhaTelemetryKeys.CoordinatorReady, status.Ready);
        if (status.Error is { } error) message.Telemetry[ZhaTelemetryKeys.CoordinatorError] = error;
        if (status.Problem is { } problem) message.Telemetry[ZhaTelemetryKeys.CoordinatorProblem] = problem;
        return message;
    }

    private DeviceStateMessage Message(string ieee, string key, object value) => new(
        ZhaExternalIds.Of(options.InstanceId, ieee),
        new Dictionary<string, object> { [key] = value },
        Timestamp: time.GetUtcNow(),
        SequenceNumber: Interlocked.Increment(ref _sequence));

    private sealed record Expectation(int Dp, double Value, TaskCompletionSource Confirmed);

    private sealed class Known(string ieee, RadioDescription description, long now)
    {
        private volatile RadioDescription _description = description;
        private volatile Expectation? _expected;
        private ushort _sequence;

        public string Ieee { get; } = ieee;

        public RadioDescription Description { get => _description; set => _description = value; }

        public Dictionary<string, double> Readings { get; } = [];

        public SemaphoreSlim Commands { get; } = new(1, 1);

        public Expectation? Expected { get => _expected; set => _expected = value; }

        public HashSet<int> Unknown { get; } = [];

        public bool? Reachable { get; set; }

        public bool Heard { get; set; }

        public bool HasLeft { get; set; }

        public long HeardAt { get; set; } = now;

        public long AskedAt { get; set; } = now;

        public long TraitsAskedAt { get; set; } = now;

        public ushort NextSequence() => unchecked(++_sequence);
    }
}
