using Reeve.Adapters.Zha.Contracts;

namespace Reeve.Adapters.Zha;

internal sealed class Pairing(TimeProvider time)
{
    internal static readonly TimeSpan InterviewTime = TimeSpan.FromMinutes(3);

    private readonly Lock _gate = new();
    private string? _flowId;
    private ZhaPairingStatus _status = new(ZhaPairingPhases.Idle);
    private long _joinedAt;
    private bool _open;
    private ZhaPairingStatus? _returned;

    public bool TryStart(string flowId)
    {
        lock (_gate)
        {
            if (IsRunning(Current())) return false;
            _flowId = flowId;
            _open = false;
            _returned = null;
            _status = new ZhaPairingStatus(ZhaPairingPhases.Waiting);
            return true;
        }
    }

    public ZhaPairingStatus? StatusFor(string flowId)
    {
        lock (_gate) return _flowId == flowId ? Current() : null;
    }

    public bool TryStop(string flowId)
    {
        lock (_gate)
        {
            if (_flowId != flowId) return false;
            _flowId = null;
            _status = new ZhaPairingStatus(ZhaPairingPhases.Idle);
            return true;
        }
    }

    public void Opened()
    {
        lock (_gate) _open = true;
    }

    public void Closed()
    {
        lock (_gate)
        {
            if (!_open || _status.Phase != ZhaPairingPhases.Waiting) return;
            _joinedAt = time.GetTimestamp();
            _status = _returned ?? new ZhaPairingStatus(ZhaPairingPhases.Failed, Message: "No device joined while the network was open.");
        }
    }

    public bool Joined(string ieee)
    {
        lock (_gate)
        {
            if (_status.Phase != ZhaPairingPhases.Waiting) return false;
            _joinedAt = time.GetTimestamp();
            _status = new ZhaPairingStatus(ZhaPairingPhases.Interviewing, ieee);
            return true;
        }
    }

    public bool Returned(string ieee)
    {
        lock (_gate)
        {
            if (_status.Phase != ZhaPairingPhases.Waiting) return false;
            _returned = new ZhaPairingStatus(ZhaPairingPhases.Interviewing, ieee);
            return true;
        }
    }

    public void InterviewFailed(string ieee, string message) => MoveFrom(ZhaPairingPhases.Interviewing, ieee,
        new ZhaPairingStatus(ZhaPairingPhases.Interviewing, ieee, Message: message));

    public void Interviewed(string ieee, string? name)
    {
        var paired = new ZhaPairingStatus(ZhaPairingPhases.Paired, ieee, name);
        MoveFrom(ZhaPairingPhases.Interviewing, ieee, paired);
        lock (_gate)
        {
            if (_returned?.Ieee == ieee) _returned = paired;
        }
    }

    public void Interrupted(string message)
    {
        lock (_gate)
        {
            if (IsRunning(_status)) _status = new ZhaPairingStatus(ZhaPairingPhases.Failed, _status.Ieee, Message: message);
        }
    }

    private void MoveFrom(string phase, string? ieee, ZhaPairingStatus next)
    {
        lock (_gate)
        {
            if (_status.Phase == phase && _status.Ieee == ieee) _status = next;
        }
    }

    private ZhaPairingStatus Current()
    {
        if (_status.Phase == ZhaPairingPhases.Interviewing && time.GetElapsedTime(_joinedAt) > InterviewTime)
        {
            _status = new ZhaPairingStatus(ZhaPairingPhases.Failed, _status.Ieee, Message:
                $"Device {_status.Ieee} joined, but did not answer every question ({_status.Message ?? "no answer yet"}). It appears once it answers: wake it by pressing its button.");
        }
        return _status;
    }

    private static bool IsRunning(ZhaPairingStatus status) =>
        status.Phase is ZhaPairingPhases.Waiting or ZhaPairingPhases.Interviewing;
}
