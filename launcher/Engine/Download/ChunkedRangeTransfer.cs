using System.Net;

namespace Dnf90.Launcher;

internal sealed class RangeUnsupported : Exception;

internal static class ChunkedRangeTransfer
{
    internal static async Task Run(ChunkMap map, CloudRoute route, CloudResponse probe, int first, int concurrency,
        TransferMonitor monitor, Action<long> progress, CancellationToken cancel)
    {
        SafeFiles.NoLinks(map.Partial);
        using var file = File.OpenHandle(map.Partial, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read,
            FileOptions.Asynchronous | FileOptions.RandomAccess);
        if (RandomAccess.GetLength(file) != map.Size) {
            var drive = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(map.Partial))!);
            if (drive.AvailableFreeSpace < map.Size + 64L * 1024 * 1024) throw new IOException("下载暂存空间不足。", unchecked((int)0x80070070));
            RandomAccess.SetLength(file, map.Size); RandomAccess.FlushToDisk(file);
            map.Save();
        }
        var positions = new long[map.Count];
        var missing = map.Missing();
        var missingSet = missing.ToHashSet();
        for (var i = 0; i < map.Count; i++) if (!missingSet.Contains(i)) positions[i] = map.Length(i);
        var progressGate = new object();
        void Advanced(int index, long count) { lock (progressGate) { positions[index] = count; progress(positions.Sum()); } }
        async Task Block(int index, CloudResponse response, CancellationToken token)
        {
            using (response) {
                var from = (long)index * ChunkMap.BlockSize; var length = map.Length(index);
                if (response.Message.StatusCode == HttpStatusCode.OK) {
                    CloudRoute.Validate(response.Message, 0, map.Size - 1, map.Size); throw new RangeUnsupported();
                }
                CloudRoute.Validate(response.Message, from, from + length - 1, map.Size);
                await using var input = await response.Message.Content.ReadAsStreamAsync(token);
                var buffer = new byte[65536]; long received = 0;
                while (true) {
                    token.ThrowIfCancellationRequested();
                    var count = await monitor.Read(input, buffer, token);
                    if (count == 0) break;
                    if (count > length - received) throw new InvalidDataException("分片负载超过签名范围。");
                    await RandomAccess.WriteAsync(file, buffer.AsMemory(0, count), from + received, token);
                    received += count; Advanced(index, received);
                }
                if (received != length) throw new IOException("分片下载中断。");
                token.ThrowIfCancellationRequested();
                map.Complete(index, file);
            }
        }
        // Probe is also a real block. No HEAD request and no second copy of its bytes.
        await Block(first, probe, cancel);
        using var batch = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        var pending = new Queue<int>(map.Missing());
        var inFlight = new List<Task>();
        Exception? failure = null;
        async Task Worker(int index)
        {
            try {
                var from = (long)index * ChunkMap.BlockSize;
                var response = await route.Open(from, from + map.Length(index) - 1, batch.Token);
                await Block(index, response, batch.Token);
            } catch (Exception error) {
                // Integrity failures outrank a concurrent fallback/cancel request.
                lock (progressGate) if (failure is null || error is InvalidDataException) failure = error;
                batch.Cancel(); throw;
            }
        }
        try {
            while (pending.Count > 0 || inFlight.Count > 0) {
                batch.Token.ThrowIfCancellationRequested();
                while (pending.Count > 0 && inFlight.Count < concurrency && !batch.IsCancellationRequested)
                    inFlight.Add(Worker(pending.Dequeue()));
                if (inFlight.Count == 0) break;
                var completed = await Task.WhenAny(inFlight); inFlight.Remove(completed); await completed;
            }
        } catch {
            batch.Cancel();
            try { await Task.WhenAll(inFlight); } catch { }
            if (failure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
            throw;
        } finally { RandomAccess.FlushToDisk(file); }
    }
}
