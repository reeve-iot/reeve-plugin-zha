using System.Collections.Concurrent;
using System.Text.Json;

namespace Reeve.Adapters.Zha;

internal sealed record RadioStatus(bool Ready, string? Error);

internal interface IRadio
{
    RadioStatus? Status { get; }

    Task<RadioResponse> RequestAsync(RadioRequest request, CancellationToken cancellationToken);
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

    private readonly ConcurrentDictionary<long, TaskCompletionSource<RadioResponse>> _pending = new();
    private readonly SemaphoreSlim _writing = new(1, 1);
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
            string failure;
            try
            {
                failure = await RunOnceAsync(received, statusChanged, stopping);
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "The Zigbee radio process failed");
                failure = ex.Message;
            }
            SetStatus(new RadioStatus(false, failure), statusChanged);

            if (time.GetElapsedTime(startedAt) > LongestPause) pause = InitialPause;
            logger.LogWarning("The Zigbee radio stopped: {Reason} It starts again in {Seconds} s", failure, pause.TotalSeconds);
            await Task.Delay(pause, time, stopping).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            pause = TimeSpan.FromTicks(Math.Min(LongestPause.Ticks, pause.Ticks * 2));
        }
    }

    private async Task<string> RunOnceAsync(Action<RadioEvent> received, Action statusChanged, CancellationToken stopping)
    {
        await using var process = processes.Start();
        using var starting = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        using var startDeadline = time.CreateTimer(_ => starting.Cancel(), null, StartTimeout, Timeout.InfiniteTimeSpan);
        var waiting = starting.Token;
        string? failure = null;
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
                        failure = failed.Message;
                        continue;
                    }
                    if (message is RadioStarted started)
                    {
                        startDeadline.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                        waiting = stopping;
                        _process = process;
                        logger.LogInformation("Zigbee network up on channel {Channel}, coordinator {Kind} {Firmware}, formed {Formed}",
                            started.Channel, started.Kind, started.Firmware, started.Formed);
                        SetStatus(new RadioStatus(true, null), statusChanged);
                    }
                    received(message);
                }
            }
        }
        catch (OperationCanceledException) when (!stopping.IsCancellationRequested)
        {
            failure = $"The coordinator did not start within {StartTimeout.TotalSeconds:0} s.";
        }
        finally
        {
            _process = null;
            FailPending();
        }
        return failure ?? "The radio process ended without a reason. Its output is in the adapter log.";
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
