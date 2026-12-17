namespace ClipJoin.Services;

/// <summary>A single monotonic deadline for all phases, including retries.</summary>
internal sealed class MergeDeadline : IAsyncDisposable
{
    private readonly TimeProvider _clock;
    private readonly long _start;
    private readonly CancellationTokenSource _source;
    private readonly ITimer _timer;
    public TimeSpan Limit { get; }
    public TimeSpan Elapsed => _clock.GetElapsedTime(_start);
    public CancellationToken Token => _source.Token;

    public static TimeSpan ForDuration(TimeSpan duration, int unknownGroups = 0) =>
        TimeSpan.FromSeconds(Math.Max(30, duration.TotalSeconds * 1.2 + unknownGroups * 7200d));

    public MergeDeadline(TimeSpan limit, CancellationToken parent, TimeProvider clock)
    {
        Limit = limit;
        _clock = clock;
        _start = clock.GetTimestamp();
        _source = CancellationTokenSource.CreateLinkedTokenSource(parent);
        _timer = clock.CreateTimer(_ => Check(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        Check();
    }

    private void Check()
    {
        // Windows timers accept at most ~49 days. Large batches can run longer.
        var left = Limit - Elapsed;
        if (left <= TimeSpan.Zero) _source.Cancel();
        else _timer.Change(TimeSpan.FromMilliseconds(Math.Clamp(Math.Ceiling(left.TotalMilliseconds), 1, uint.MaxValue - 1)),
            Timeout.InfiniteTimeSpan);
    }

    public async ValueTask DisposeAsync()
    {
        await _timer.DisposeAsync();
        _source.Dispose();
    }
}

/// <summary>Track actual encoded seconds across all workers. Ignore startup and tiny samples.</summary>
internal sealed class TranscodeEstimate(double duration)
{
    private double _firstSeconds, _lastSeconds, _startedAt;
    public TimeSpan Total { get; private set; }

    public void Observe(double seconds, TimeSpan elapsed)
    {
        if (duration <= 0 || !double.IsFinite(seconds) || seconds <= _lastSeconds) return;
        if (_lastSeconds == 0)
        {
            _firstSeconds = seconds;
            _startedAt = elapsed.TotalSeconds;
        }
        _lastSeconds = seconds;

        if (seconds + 0.001 >= duration)
        {
            Total = elapsed;
            return;
        }
        var encoded = seconds - _firstSeconds;
        var measured = elapsed.TotalSeconds - _startedAt;
        if (measured < 10 || encoded < Math.Clamp(duration * 0.02, 5, 30)) return;
        Total = Estimate(elapsed.TotalSeconds + measured * (duration - seconds) / encoded);
    }

    public static TimeSpan Estimate(double seconds) =>
        seconds > 0 && seconds < TimeSpan.MaxValue.TotalSeconds - 1 ? TimeSpan.FromSeconds(seconds) : TimeSpan.Zero;
}
