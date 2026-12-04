using System.Diagnostics;
using System.Net.Http.Headers;

namespace Dnf90.Launcher;

internal sealed record DownloadTiming
{
    internal TimeSpan Warmup { get; init; } = TimeSpan.FromSeconds(10);
    internal TimeSpan Window { get; init; } = TimeSpan.FromSeconds(15);
    internal TimeSpan Interval { get; init; } = TimeSpan.FromSeconds(1);
    internal TimeSpan Budget { get; init; } = TimeSpan.FromMinutes(30);
    internal Func<TimeSpan, CancellationToken, Task> Delay { get; init; } = Task.Delay;

    internal static TimeSpan? RetryAfter(RetryConditionHeaderValue? header, DateTimeOffset now)
    {
        if (header?.Delta is { } delta && delta >= TimeSpan.Zero) return delta;
        if (header?.Date is { } date) return date > now ? date - now : TimeSpan.Zero;
        return null;
    }
    internal static TimeSpan RetryDelay(TimeSpan? minimum, int failures, double jitter)
    {
        var wait = minimum ?? TimeSpan.FromSeconds(Math.Min(10, 1 << Math.Min(4, Math.Max(0, failures - 1))));
        return wait + TimeSpan.FromSeconds(Math.Min(2, wait.TotalSeconds * .25) * Math.Clamp(jitter, 0, 1));
    }
}

// A monotonic, bounded sliding window. The production monitor samples it even
// while ReadAsync is blocked; bytes arriving are not its clock.
internal sealed class DownloadRateWindow(DownloadTiming timing)
{
    private readonly Queue<(TimeSpan Time, long Bytes)> samples = new();
    internal bool Observe(TimeSpan elapsed, long bytes, long remaining)
    {
        if (elapsed < timing.Warmup) return false;
        samples.Enqueue((elapsed, bytes));
        while (samples.Count > 1 && samples.ElementAt(1).Time <= elapsed - timing.Window) samples.Dequeue();
        var first = samples.Peek(); var span = elapsed - first.Time;
        return span >= timing.Window && remaining > 512 * 1024 &&
            (bytes - first.Bytes) / span.TotalSeconds < 32 * 1024;
    }
}
