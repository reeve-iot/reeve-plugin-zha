using System.Collections.Concurrent;
using System.Text.Json;

namespace Reeve.Adapters.Zha;

internal sealed record RadioStatus(bool Ready, string? Error, string? Problem = null);

internal interface IRadio
{
    RadioStatus? Status { get; }

    Task<RadioResponse> RequestAsync(RadioRequest request, CancellationToken cancellationToken);

    Task<string?> StartNewNetworkAsync(CancellationToken cancellationToken);
}

internal sealed class RadioLink(
    ZhaAdapterOptions options,
    IRadioProcessFactory processes,
    ILogger<RadioLink> logger,
    TimeProvider time) : IRadio
{
    internal const string Unavailable = "coordinator";
    internal static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(60);
    internal static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(90);
    internal static readonly TimeSpan InitialPause = TimeSpan.FromSeconds(1);
    internal static readonly TimeSpan LongestPause = TimeSpan.FromSeconds(60);

    private const string AlreadyRunning = "The Zigbee network is running or starting. A new one can only be started when the coordinator holds none.";
    private const string Stopping = "The adapter is stopping.";

    private readonly ConcurrentDictionary<long, TaskCompletionSource<RadioResponse>> _pending = new();
    private readonly SemaphoreSlim _writing = new(1, 1);
    private readonly Lock _gate = new();
    private TaskCompletionSource<string?>? _newNetwork;
    private TaskCompletionSource<string?>? _ordered;
    private CancellationTokenSource? _pause;
    private IRadioProcess? _process;
    private volatile RadioStatus? _status;
    private long _lastId;

    public RadioStatus? Status => _status;

    public async Task RunAsync(Action<RadioEvent> received, Action statusChanged, CancellationToken stopping)
    {
        if (options.ConfigurationError is { } error)
        {
            logger.LogError("The Zigbee radio is not started: {Reason}", error);
            SetStatus(new RadioStatus(false, error), statusChanged);
            return;
        }

        var pause = InitialPause;
        while (!stopping.IsCancellationRequested)
        {
            var startedAt = time.GetTimestamp();
            RadioFailed failure;
            var newNetwork = TakeNewNetworkRequest();
            try
            {
                failure = await RunOnceAsync(newNetwork, received, statusChanged, stopping);
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested)
            {
                AnswerOrdered(Stopping);
                AnswerWaiting(Stopping);
                return;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "The Zigbee radio process failed");
                failure = new RadioFailed(ex.Message);
            }
            AnswerOrdered(failure.Message);
            SetStatus(new RadioStatus(false, failure.Message, failure.Code), statusChanged);

            if (time.GetElapsedTime(startedAt) > LongestPause) pause = InitialPause;
            logger.LogWarning("The Zigbee radio stopped: {Reason} It starts again in {Seconds} s", failure.Message, pause.TotalSeconds);
            await PauseAsync(pause, stopping);
            pause = TimeSpan.FromTicks(Math.Min(LongestPause.Ticks, pause.Ticks * 2));
        }
    }

    public async Task<string?> StartNewNetworkAsync(CancellationToken cancellationToken)
    {
        if (options.ConfigurationError is { } error) return error;
        TaskCompletionSource<string?> request;
        lock (_gate)
        {
            if (Status is not { Ready: false }) return AlreadyRunning;
            request = _ordered ?? (_newNetwork ??= new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously));
            _pause?.Cancel();
        }
        return await request.Task.WaitAsync(cancellationToken);
    }

    private bool TakeNewNetworkRequest()
    {
        lock (_gate)
        {
            _ordered = _newNetwork;
            _newNetwork = null;
            return _ordered is not null;
        }
    }

    private void AnswerOrdered(string? outcome)
    {
        lock (_gate)
        {
            _ordered?.TrySetResult(outcome);
            _ordered = null;
        }
    }

    private void AnswerWaiting(string outcome)
    {
        lock (_gate)
        {
            _newNetwork?.TrySetResult(outcome);
            _newNetwork = null;
        }
    }

    private async Task PauseAsync(TimeSpan pause, CancellationToken stopping)
    {
        using var interrupted = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        lock (_gate)
        {
            if (_newNetwork is not null) return;
            _pause = interrupted;
        }
        await Task.Delay(pause, time, interrupted.Token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        lock (_gate) _pause = null;
    }

    private async Task<RadioFailed> RunOnceAsync(bool newNetwork, Action<RadioEvent> received, Action statusChanged, CancellationToken stopping)
    {
        await using var process = processes.Start(newNetwork);
        using var starting = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        using var startDeadline = time.CreateTimer(_ => starting.Cancel(), null, StartTimeout, Timeout.InfiniteTimeSpan);
        var waiting = starting.Token;
        RadioFailed? failure = null;
        try
        {
            while (await process.Lines.WaitToReadAsync(waiting))
            {
                while (process.Lines.TryRead(out var line))
                {
                    if (Parse(line) is not { } message) continue;
                    if (message is RadioResponse response)
                    {
                        if (_pending.TryRemove(response.Id, out var pending)) pending.TrySetResult(response);
                        continue;
                    }
                    if (message is RadioFailed failed)
                    {
                        failure = failed;
                        continue;
                    }
                    if (message is RadioStarted started)
                    {
                        startDeadline.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                        waiting = stopping;
                        _process = process;
                        LogStarted(started);
                        SetStatus(new RadioStatus(true, null), statusChanged);
                    }
                    if (message is RadioNotice notice)
                    {
                        SetStatus(new RadioStatus(true, notice.Message, notice.Code), statusChanged);
                        continue;
                    }
                    received(message);
                    if (message is RadioStarted)
                    {
                        AnswerOrdered(null);
                        AnswerWaiting(AlreadyRunning);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (!stopping.IsCancellationRequested)
        {
            failure = new RadioFailed($"The coordinator did not start within {StartTimeout.TotalSeconds:0} s.");
        }
        finally
        {
            _process = null;
            FailPending();
        }
        return failure ?? new RadioFailed("The radio process ended without a reason. Its output is in the adapter log.");
    }

    private void LogStarted(RadioStarted started)
    {
        if (!logger.IsEnabled(LogLevel.Information)) return;
        logger.LogInformation("Zigbee network up on channel {Channel}, coordinator {Kind} {Firmware}, formed {Formed}",
            started.Channel, started.Kind, started.Firmware, started.Formed);
    }

    private RadioEvent? Parse(string line)
    {
        try
        {
            return JsonSerializer.Deserialize(line, RadioJson.Default.RadioEvent);
        }
        catch (JsonException ex)
        {
            logger.LogError(ex, "The radio process sent a line that cannot be read");
            return null;
        }
    }

    public async Task<RadioResponse> RequestAsync(RadioRequest request, CancellationToken cancellationToken)
    {
        var id = Interlocked.Increment(ref _lastId);
        var pending = new TaskCompletionSource<RadioResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = pending;
        try
        {
            if (_process is not { } process) return NotRunning(id);
            await _writing.WaitAsync(cancellationToken);
            try
            {
                await process.WriteLineAsync(JsonSerializer.Serialize(request with { Id = id }, RadioJson.Default.RadioRequest), cancellationToken);
            }
            finally
            {
                _writing.Release();
            }
            if (!ReferenceEquals(_process, process)) return pending.Task.IsCompleted ? await pending.Task : NotRunning(id);
            return await pending.Task.WaitAsync(RequestTimeout, time, cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            return NotRunning(id);
        }
        catch (TimeoutException)
        {
            return new RadioResponse(id, new RadioFailure("timeout", "The radio process did not answer."));
        }
        finally
        {
            _pending.TryRemove(id, out _);
        }
    }

    private void FailPending()
    {
        foreach (var (id, pending) in _pending) pending.TrySetResult(NotRunning(id));
    }

    private RadioResponse NotRunning(long id) =>
        new(id, new RadioFailure(Unavailable, $"The Zigbee coordinator is not available. {_status?.Error ?? "It is starting."}"));

    private void SetStatus(RadioStatus status, Action statusChanged)
    {
        if (status == _status) return;
        _status = status;
        statusChanged();
    }
}
