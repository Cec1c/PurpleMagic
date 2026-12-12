namespace Dnf90.Launcher;

internal static class ContentTransferQueue
{
    internal static async Task Run(ContentFile[] plan, Func<int, ContentFile, Action<long>, CancellationToken, Task> prepare,
        Func<string> channel, Action<DownloadProgress> progress, CancellationToken cancel)
    {
        var items = plan.Select((file, index) => (File: file, Index: index)).ToArray();
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        var counts = new long[plan.Length];
        var observed = new bool[plan.Length];
        var gate = new object();
        var meter = new DownloadProgressMeter(progress);
        async Task One((ContentFile File, int Index) item)
        {
            lifetime.Token.ThrowIfCancellationRequested();
            void Report(long bytes) {
                lock (gate) {
                    counts[item.Index] = Math.Clamp(bytes, 0, ContentUpdater.TransferSize(item.File));
                    meter.Observe(counts.Sum(), channel(), item.File.Path, countDelta: observed[item.Index]);
                    observed[item.Index] = true;
                }
            }
            try {
                await prepare(item.Index, item.File, Report, lifetime.Token);
                Report(ContentUpdater.TransferSize(item.File));
            } catch { lifetime.Cancel(); throw; }
        }
        // The two phases never overlap: a large file owns at most four connections.
        foreach (var item in items.Where(i => ContentUpdater.TransferSize(i.File) >= ChunkMap.Threshold)) await One(item);
        // Group ownership covers download AND plaintext staging; duplicate blobs cannot contend on .lock.
        var groups = items.Where(i => ContentUpdater.TransferSize(i.File) < ChunkMap.Threshold)
            .GroupBy(i => ((i.File.Compression == "gzip" ? i.File.BlobSha256 : i.File.Sha256).ToLowerInvariant(), ContentUpdater.TransferSize(i.File)));
        using var slots = new SemaphoreSlim(3);
        async Task Group(IEnumerable<(ContentFile File, int Index)> group)
        {
            await slots.WaitAsync(lifetime.Token);
            try { foreach (var item in group) await One(item); }
            finally { slots.Release(); }
        }
        var tasks = groups.Select(Group).ToArray();
        // WhenAll waits for all cancellations and file closes, before the caller can dispose its transaction.
        await Task.WhenAll(tasks);
        cancel.ThrowIfCancellationRequested();
        meter.Observe(counts.Sum(), channel(), force: true);
    }
}
