using Microsoft.Extensions.Logging;
using Reeve.PluginAbstractions;

namespace Reeve.Plugins.Zha;

public sealed partial class ZhaPlugin
{
    internal static readonly TimeSpan SessionCheckInterval = TimeSpan.FromSeconds(10);

    private readonly CancellationTokenSource _stopping = new();
    private Task _sessionWatch = Task.CompletedTask;
    private volatile WorkloadSessionOwnership _session = WorkloadSessionOwnership.Unknown;

    private void StartWatchingSession()
    {
        if (_sender is not null) _sessionWatch = WatchSessionAsync(_sender, _stopping.Token);
    }

    private async Task StopWatchingSessionAsync()
    {
        if (!_stopping.IsCancellationRequested) await _stopping.CancelAsync();
        await _sessionWatch;
        _stopping.Dispose();
    }

    private async Task WatchSessionAsync(IWorkloadCommandSender sender, CancellationToken stopping)
    {
        while (!stopping.IsCancellationRequested)
        {
            try
            {
                _session = await sender.GetSessionOwnershipAsync(AdapterWorkloadId, stopping);
            }
            catch (Exception ex) when (!stopping.IsCancellationRequested)
            {
                _session = WorkloadSessionOwnership.Unknown;
                if (_logger.IsEnabled(LogLevel.Debug))
                {
                    _logger.LogDebug(ex, "[Zha:{InstanceId}] could not read who holds the adapter session", InstanceId);
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            await Task.Delay(SessionCheckInterval, Time, stopping).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    private void RecordSession(WorkloadCommandAwaitOutcome outcome)
    {
        if (outcome == WorkloadCommandAwaitOutcome.NoSession) _session = WorkloadSessionOwnership.NoSession;
        if (outcome == WorkloadCommandAwaitOutcome.NoTarget) _session = WorkloadSessionOwnership.NoTarget;
    }
}
