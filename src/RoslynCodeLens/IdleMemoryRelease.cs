namespace RoslynCodeLens;

/// <summary>
/// Hands the memory of a superseded solution back to the operating system once the server is idle (#790). A full
/// reload replaces the whole solution, and an idle server runs no full collection by itself, so the old one would
/// stay committed. Only a blocking, compacting collection returns that memory, and it pauses every query for up to
/// seconds on a large solution. So it does not run right after the reload, when the query that caused it still has to
/// be answered, but once no tool call, background task or warm-up has run for the quiet period. By then none that
/// started before the reload still holds the old solution.
/// </summary>
internal sealed class IdleMemoryRelease
{
    /// <summary>The one the server uses: a collection covers the whole process, and so does its pause.</summary>
    public static IdleMemoryRelease Shared { get; } =
        new(MemoryRelease.CollectAndDecommit, TimeSpan.FromSeconds(10), TimeProvider.System);

    private readonly Action _release;
    private readonly TimeSpan _quietPeriod;
    private readonly TimeProvider _time;
    private readonly ITimer _timer;
    private readonly Lock _lock = new();
    private bool _requested;
    private int _running;
    private long _quietSince;

    public IdleMemoryRelease(Action release, TimeSpan quietPeriod, TimeProvider time)
    {
        _release = release;
        _quietPeriod = quietPeriod;
        _time = time;
        _timer = time.CreateTimer(
            static state => ((IdleMemoryRelease)state!).ReleaseIfRequested(),
            this, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    /// <summary>Asks for a release after the quiet period. Requests made before it runs share one release.</summary>
    public void Request()
    {
        lock (_lock)
        {
            _requested = true;
            StartQuietPeriod();
        }
    }

    /// <summary>Holds back a release until the returned scope is disposed and the quiet period has passed again.</summary>
    public IDisposable BeginWork()
    {
        lock (_lock)
            _running++;
        return new Work(this);
    }

    private void EndWork()
    {
        lock (_lock)
        {
            if (--_running == 0 && _requested)
                StartQuietPeriod();
        }
    }

    private void StartQuietPeriod()
    {
        _quietSince = _time.GetTimestamp();
        _timer.Change(_quietPeriod, Timeout.InfiniteTimeSpan);
    }

    private void ReleaseIfRequested()
    {
        lock (_lock)
        {
            // With work running, the request stays: the end of that work starts the quiet period again.
            if (!_requested || _running > 0)
                return;

            // Restarting the timer does not stop a callback that already waits for the lock.
            var remaining = _quietPeriod - _time.GetElapsedTime(_quietSince);
            if (remaining > TimeSpan.Zero)
            {
                _timer.Change(remaining, Timeout.InfiniteTimeSpan);
                return;
            }
            _requested = false;
        }

        // Outside the lock: the collection also waits for finalizers, and a slow one would hold up every tool call.
        // Work that starts between the check and the collection is paused like work that starts during it.
        _release();
    }

    private sealed class Work(IdleMemoryRelease owner) : IDisposable
    {
        private IdleMemoryRelease? _owner = owner;

        public void Dispose() => Interlocked.Exchange(ref _owner, null)?.EndWork();
    }
}
