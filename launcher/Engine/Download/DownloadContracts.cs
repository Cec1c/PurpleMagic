using System.Collections.Concurrent;
using System.Diagnostics;

namespace Dnf90.Launcher;

internal sealed record DownloadEngineOptions
{
    internal string SourcePreference { get; init; } = "auto";
    internal bool UseSystemProxyForCloud { get; init; }
    internal bool ForceInitialRefresh { get; init; }
    internal Action<DownloadProgress>? Progress { get; init; }
    internal Action<DownloadSummary>? Summary { get; init; }
    internal void Validate()
    {
        if (SourcePreference is not ("auto" or "primary" or "backup"))
            throw new InvalidDataException("更新线路设置无效。");
    }
}

internal readonly record struct DownloadProgress(long Bytes, long BytesPerSecond, string Channel, string File = "");
internal sealed record DownloadSummary(string File, string ProviderSlot, string ProviderHost, bool Chunked,
    long AverageKbps, int SlowSwitches, int Retries, string Status);

// One launcher lifetime, never persisted. A missing backup object does not disable other blobs.
internal sealed class DownloadSession
{
    private readonly object routeGate = new();
    private string automaticSlot = "auto";
    private readonly Dictionary<string, int> failures = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<(string Hash, long Size, string Slot), byte> unavailable = new();

    internal string Select(string preference, string hash, long size)
    {
        var key = hash.ToLowerInvariant();
        lock (routeGate)
        {
            var slot = preference is "primary" or "backup" ? preference : automaticSlot;
            if (slot is "primary" or "backup" && unavailable.ContainsKey((key, size, slot)))
            {
                var other = Other(slot);
                slot = unavailable.ContainsKey((key, size, other)) ? "auto" : other;
            }
            return slot;
        }
    }

    internal string SwitchAutomaticRoute()
    {
        lock (routeGate)
        {
            automaticSlot = automaticSlot == "backup" ? "primary" : "backup";
            failures[automaticSlot] = 0;
            return automaticSlot;
        }
    }

    internal void NoteFailure(string slot)
    {
        if (slot is not ("primary" or "backup")) return;
        lock (routeGate)
        {
            var count = failures.TryGetValue(slot, out var previous) ? previous + 1 : 1;
            failures[slot] = count;
            if (count >= 2)
            {
                automaticSlot = Other(slot);
                failures[slot] = 0;
            }
        }
    }

    internal void NoteSuccess(string slot)
    {
        if (slot is not ("primary" or "backup")) return;
        lock (routeGate) failures[slot] = 0;
    }

    internal void MarkUnavailable(string hash, long size, string slot)
    {
        if (slot is "primary" or "backup") unavailable.TryAdd((hash.ToLowerInvariant(), size, slot), 0);
    }

    private static string Other(string slot) => slot == "backup" ? "primary" : "backup";
}

internal sealed class TransferFailure(bool provider, TimeSpan? retryAfter = null, bool slow = false, bool throttled = false,
    string? unavailableSlot = null) : IOException
{
    internal bool Provider { get; } = provider;
    internal TimeSpan? RetryAfter { get; } = retryAfter;
    internal bool Slow { get; } = slow;
    internal bool Throttled { get; } = throttled;
    internal string? UnavailableSlot { get; } = unavailableSlot;
}
internal sealed class DownloadUnavailableException(string message) : IOException(message);

// Only the owner of this meter invokes UI progress, under a short lock. No network I/O inside.
internal sealed class DownloadProgressMeter(Action<DownloadProgress>? report)
{
    private readonly object gate = new();
    private readonly Stopwatch clock = Stopwatch.StartNew();
    private readonly Queue<(double Time, long Bytes)> samples = new();
    private double lastReport = -1;
    private long lastBytes, received;
    internal long BytesReceived { get { lock (gate) return received; } }
    internal void Observe(long bytes, string channel, string file = "", bool force = false, bool countDelta = true)
    {
        lock (gate) {
            var now = clock.Elapsed.TotalSeconds;
            if (samples.Count == 0) samples.Enqueue((now, received));
            else if (countDelta) received += Math.Max(0, bytes - lastBytes);
            lastBytes = bytes;
            while (samples.Count > 1 && samples.ElementAt(1).Time < now - 2) samples.Dequeue();
            var first = samples.Peek();
            var rate = now - first.Time >= .1 ? (long)((received - first.Bytes) / (now - first.Time)) : 0;
            if (now - lastReport < .1 && !force) return;
            samples.Enqueue((now, received)); lastReport = now;
            report?.Invoke(new(bytes, rate, channel, file));
        }
    }
}
