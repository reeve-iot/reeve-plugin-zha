using Reeve.Adapters.Protocol.MockGateway;

namespace Reeve.Adapters.Zha.TestSupport;

internal sealed class GatewayFrameSignal(Action recorded)
{
    private readonly TaskCompletionSource<GatewayFrameRecorder> _recorder = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _arriving;

    public void Observe(GatewayFrameRecorder recorder) => _recorder.TrySetResult(recorder);

    public DateTimeOffset Timestamp()
    {
        _ = AnnounceOnceRecordedAsync(Interlocked.Increment(ref _arriving));
        return DateTimeOffset.UtcNow;
    }

    private async Task AnnounceOnceRecordedAsync(int count)
    {
        var recorder = await _recorder.Task;
        while (recorder.Frames.Count < count) await Task.Yield();
        recorded();
    }
}
