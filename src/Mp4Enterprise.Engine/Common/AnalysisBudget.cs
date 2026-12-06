namespace Mp4Enterprise.Engine.Common;

/// <summary>
/// The single place that says how much one job may consume: wall-clock time, source bytes read and bytes of
/// analysis state held in memory. Stages charge it as they read or allocate and poll <see cref="ShouldStop"/>
/// between units of work, so exhaustion always ends in an explicit partial result, never an exception or a hang.
/// Caller cancellation is a different thing from exhaustion and is reported by throwing.
/// </summary>
internal sealed class AnalysisBudget
{
    private readonly CancellationToken caller;
    private readonly long startTicks = System.Diagnostics.Stopwatch.GetTimestamp();
    private readonly TimeSpan timeout;
    private readonly long maxReadBytes;
    private readonly long maxStateBytes;
    private long readBytes;
    private long stateBytes;

    public AnalysisBudget(TimeSpan timeout, long maxReadBytes, long maxStateBytes, CancellationToken caller)
    {
        this.timeout = timeout;
        this.maxReadBytes = maxReadBytes;
        this.maxStateBytes = maxStateBytes;
        this.caller = caller;
    }

    public static AnalysisBudget Unlimited(CancellationToken caller = default) =>
        new(TimeSpan.FromDays(1), long.MaxValue, long.MaxValue, caller);

    public CancellationToken Token => caller;
    public TimeSpan Elapsed => System.Diagnostics.Stopwatch.GetElapsedTime(startTicks);
    public long ReadBytes => Interlocked.Read(ref readBytes);
    public long StateBytes => Interlocked.Read(ref stateBytes);
    public bool TimeExpired => Elapsed >= timeout;
    /// <summary>Wall-clock time left before the analysis runs out of its allowance; never negative.</summary>
    public TimeSpan Remaining => timeout > Elapsed ? timeout - Elapsed : TimeSpan.Zero;
    public bool ReadExhausted => ReadBytes >= maxReadBytes;

    /// <summary>Stable machine-readable reason a budget ran out, or null while all budgets hold.</summary>
    public string? ExhaustedReason => TimeExpired ? "time-budget" : ReadExhausted ? "read-budget" : null;

    public void AddRead(long bytes) => Interlocked.Add(ref readBytes, bytes);

    /// <summary>Accounts for analysis state about to be allocated; false means it would exceed the state budget.</summary>
    public bool TryReserveState(long bytes)
    {
        while (true)
        {
            var current = Interlocked.Read(ref stateBytes);
            if (bytes < 0 || current > maxStateBytes - bytes) return false;
            if (Interlocked.CompareExchange(ref stateBytes, current + bytes, current) == current) return true;
        }
    }

    public void ReleaseState(long bytes) => Interlocked.Add(ref stateBytes, -bytes);

    /// <summary>
    /// Throws <see cref="OperationCanceledException"/> when the caller cancelled; returns true when a budget ran out
    /// and the stage should finish gracefully with a partial result.
    /// </summary>
    public bool ShouldStop()
    {
        caller.ThrowIfCancellationRequested();
        return TimeExpired || ReadExhausted;
    }
}
