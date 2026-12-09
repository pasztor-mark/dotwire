namespace Dotwire.Readiness;

public class ReadinessState(TimeProvider time)
{
    private static readonly TimeSpan MaxAge = TimeSpan.FromSeconds(6);

    private sealed record Snapshot(IReadOnlyList<ReadinessResult> Results, long Timestamp);

    private volatile Snapshot? _snapshot;
    private volatile bool _draining;

    public bool Draining => _draining;
    public void BeginDraining() => _draining = true;

    public void Record(IReadOnlyList<ReadinessResult> results) =>
        _snapshot = new Snapshot(results, time.GetTimestamp());

    public bool IsReady
    {
        get
        {
            if (_draining) return false;
            var snap = _snapshot;
            if (snap is null) return false;
            if (time.GetElapsedTime(snap.Timestamp) > MaxAge) return false;
            if (snap.Results.Any(x => x.ErrorType is not null)) return false;
            return true;
        }
    }
    
}