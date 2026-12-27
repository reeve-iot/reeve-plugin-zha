using Microsoft.Extensions.Time.Testing;

namespace Reeve.Adapters.Zha.Tests;

internal sealed class CountingTime(Action changed) : FakeTimeProvider
{
    private int _timers;

    public int Timers => Volatile.Read(ref _timers);

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = base.CreateTimer(callback, state, dueTime, period);
        Interlocked.Increment(ref _timers);
        changed();
        return timer;
    }
}
