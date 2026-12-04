using System.Diagnostics;

namespace Haul.Core.Downloads;

/// <summary>Token bucket shared by every connection, so the limit applies to the whole app.</summary>
public sealed class BandwidthLimiter
{
    private readonly Lock _gate = new();
    private double _tokens;
    private long _lastTicks = Stopwatch.GetTimestamp();
    private long _bytesPerSecond;

    /// <summary>0 means unlimited.</summary>
    public long BytesPerSecond
    {
        get => Interlocked.Read(ref _bytesPerSecond);
        set => Interlocked.Exchange(ref _bytesPerSecond, Math.Max(0, value));
    }

    public ValueTask WaitAsync(int bytes, CancellationToken cancellationToken)
    {
        var rate = BytesPerSecond;
        if (rate <= 0)
        {
            return ValueTask.CompletedTask;
        }

        TimeSpan delay;
        lock (_gate)
        {
            var now = Stopwatch.GetTimestamp();
            var elapsed = Stopwatch.GetElapsedTime(_lastTicks, now).TotalSeconds;
            _lastTicks = now;
            // Allow at most a quarter second of burst.
            _tokens = Math.Min(rate / 4.0, _tokens + (elapsed * rate));
            _tokens -= bytes;
            delay = _tokens >= 0 ? TimeSpan.Zero : TimeSpan.FromSeconds(-_tokens / rate);
        }

        return delay > TimeSpan.Zero
            ? new ValueTask(Task.Delay(delay, cancellationToken))
            : ValueTask.CompletedTask;
    }
}
