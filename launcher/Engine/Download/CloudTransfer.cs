using System.Diagnostics;
using System.Net;
using ServerS5A3;

namespace Dnf90.Launcher;

internal sealed class CloudTransfer(HttpClient gateway, HttpClient cloud, Action<Uri> requireProvider,
    bool cloudOnly, DownloadTiming timing, TimeSpan idleTimeout, DownloadEngineOptions options, DownloadSession session)
{
    internal static bool IsLocalStorageIO(IOException io) =>
        ((uint)io.HResult >> 16) == 0x8007 && (io.HResult & 0xffff) is 32 or 33 or 39 or 112;

    internal async Task Download(Uri entry, string hash, long size, string partial, string file,
        Action<long>? byteProgress, Action<DownloadProgress> progress, CancellationToken cancel)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        deadline.CancelAfter(timing.Budget);
        var token = deadline.Token;
        var clock = Stopwatch.StartNew(); var failures = 0; var slowSwitches = 0;
        var retries = 0; var concurrency = 4; var chunked = false; var status = "failed";
        var route = new CloudRoute(entry, gateway, cloud, requireProvider, cloudOnly,
            session.Select(options.SourcePreference, hash, size), idleTimeout, options.ForceInitialRefresh);
        var meter = new DownloadProgressMeter(progress);
        ChunkMap? map = null;
        void Report(long count, bool force = false, bool baseline = false)
        {
            meter.Observe(count, route.Channel, file, force);
            // Preserve the facade callback's per-write/cancellation contract. UI throttling is separate.
            if (!baseline || count > 0) byteProgress?.Invoke(count);
        }
        void Recovered() { Interlocked.Exchange(ref failures, 0); Interlocked.Exchange(ref slowSwitches, 0); }
        try {
            token.ThrowIfCancellationRequested();
            map = ChunkMap.Load(partial, hash, size);
            // A valid bitmap is authoritative even when a preallocated file happens to hash correctly.
            if (map is null || map.Missing().Length == 0) {
                if (await SafeFiles.Matches(partial, size, hash, token)) { Verified(); return; }
                if (map is not null) throw new InvalidDataException("资源摘要不匹配。");
                if (Length() >= size) File.Delete(partial);
            }
            for (var attempt = 0; attempt < 20; attempt++) {
                token.ThrowIfCancellationRequested();
                var offset = map?.CompletedBytes ?? Length();
                Report(offset, true, baseline: true);
                var generation = route.Generation;
                await using var monitor = new TransferMonitor(timing, idleTimeout, size - offset, Recovered, token);
                try {
                    var useChunks = size >= ChunkMap.Threshold && (map is not null || offset == 0);
                    var first = map?.Missing().FirstOrDefault() ?? 0;
                    var start = useChunks ? (long)first * ChunkMap.BlockSize : offset;
                    using var response = await route.Open(start, useChunks ? Math.Min(size, start + ChunkMap.BlockSize) - 1 : null, monitor.Token);
                    if (useChunks && response.Provider && response.Message.StatusCode == HttpStatusCode.PartialContent) {
                        CloudRoute.Validate(response.Message, start, Math.Min(size, start + ChunkMap.BlockSize) - 1, size);
                        map ??= new ChunkMap(partial, hash, size, []);
                        chunked = true;
                        try {
                            await ChunkedRangeTransfer.Run(map, route, response, first, Math.Min(concurrency, CloudHostPolicy.IsBaiduHost(route.Host) ? 2 : 4),
                                monitor, bytes => Report(bytes), monitor.Token);
                        } catch (RangeUnsupported) {
                            // Run has cancelled/joined every writer and closed the handle before we truncate.
                            map.ToPrefix(); map = null;
                            offset = Length(); Report(offset, true);
                            await monitor.StopMonitoring();
                            using var fallback = await route.Open(offset, null, token);
                            await Single(fallback, offset);
                        }
                    } else {
                        if (map is not null) { map.ToPrefix(); map = null; }
                        await monitor.StopMonitoring();
                        await Single(response, Length());
                    }
                    token.ThrowIfCancellationRequested();
                    if (!await SafeFiles.Matches(partial, size, hash, token)) throw new InvalidDataException("资源摘要不匹配。");
                    Verified(); return;
                } catch (InvalidDataException) { throw; }
                catch (IOException error) when (IsLocalStorageIO(error)) { throw; }
                catch (Exception error) when (error is IOException or HttpRequestException or OperationCanceledException) {
                    token.ThrowIfCancellationRequested();
                    var failure = error as TransferFailure ?? new TransferFailure(route.Host != "", slow: monitor.Slow);
                    var advanced = (map?.CompletedBytes ?? Length()) - offset;
                    if (advanced >= 256 * 1024) Interlocked.Exchange(ref failures, 0); else Interlocked.Increment(ref failures);
                    if (failure.Slow) Interlocked.Increment(ref slowSwitches);
                    retries++;
                    if (failure.UnavailableSlot is { } unavailableSlot) session.MarkUnavailable(hash, size, unavailableSlot);
                    else session.NoteFailure(route.ActiveSlot);
                    if (failure.Throttled) concurrency = Math.Max(1, concurrency / 2);
                    if (Volatile.Read(ref failures) >= 6 || Volatile.Read(ref slowSwitches) >= 6 || attempt == 19) throw Unavailable(failure.Provider);
                    var previousPreference = route.Preference;
                    route.Preference = session.Select(options.SourcePreference, hash, size);
                    // Sole refresh owner: all same-generation failed blocks have already been joined.
                    route.Refresh(generation, failure.Provider);
                    var switchedUnavailableRoute = failure.UnavailableSlot is not null &&
                        (route.Preference is "primary" or "backup") && route.Preference != previousPreference;
                    var pause = switchedUnavailableRoute
                        ? TimeSpan.Zero
                        : DownloadTiming.RetryDelay(failure.RetryAfter, Volatile.Read(ref failures), Random.Shared.NextDouble());
                    if (pause > TimeSpan.FromSeconds(120) || pause >= timing.Budget - clock.Elapsed) throw Unavailable(failure.Provider);
                    await timing.Delay(pause, token);
                }
            }
        } catch (OperationCanceledException) { status = cancel.IsCancellationRequested ? "cancelled" : "timeout"; throw; }
        finally {
            options.Summary?.Invoke(new(file, route.Channel == "源站直连" ? "direct" : route.Host == "" ? route.ActiveSlot : route.ProviderSlot, route.Host,
                chunked, (long)(meter.BytesReceived / Math.Max(.001, clock.Elapsed.TotalSeconds) / 1024), slowSwitches, retries, status));
        }
        long Length() => File.Exists(partial) ? new FileInfo(partial).Length : 0;
        void Verified()
        {
            SafeFiles.NoLinks(partial + ".chunks"); File.Delete(partial + ".chunks");
            session.NoteSuccess(route.ProviderSlot);
            status = "complete"; Report(size, true);
        }
        async Task Single(CloudResponse response, long offset)
        {
            if (response.Message.StatusCode == HttpStatusCode.OK) offset = 0;
            // A mode change can discard holes or restart a full 200. Its watchdog gets the actual remaining bytes.
            await using var monitor = new TransferMonitor(timing, idleTimeout, size - offset, Recovered, token);
            try { await Save(response.Message, offset, monitor, monitor.Token); }
            catch (OperationCanceledException) when (monitor.Slow && !token.IsCancellationRequested) {
                throw new TransferFailure(response.Provider, slow: true);
            }
        }
        async Task Save(HttpResponseMessage response, long offset, TransferMonitor monitor, CancellationToken ct)
        {
            if (response.StatusCode == HttpStatusCode.OK) offset = 0;
            CloudRoute.Validate(response, offset, size - 1, size);
            SafeFiles.NoLinks(partial);
            await using var input = await response.Content.ReadAsStreamAsync(ct);
            await using var output = new FileStream(partial, offset == 0 ? FileMode.Create : FileMode.Append, FileAccess.Write, FileShare.None, 65536, true);
            var buffer = new byte[65536]; long received = 0;
            try {
                while (true) {
                    ct.ThrowIfCancellationRequested();
                    var read = await monitor.Read(input, buffer, ct);
                    if (read == 0) break;
                    if (read > size - offset - received) throw new InvalidDataException("下载负载超过签名大小。");
                    await output.WriteAsync(buffer.AsMemory(0, read), ct); received += read; Report(offset + received);
                }
                if (offset + received != size) throw new IOException("下载中断。");
            } finally { await output.FlushAsync(CancellationToken.None); output.Flush(true); }
        }
    }
    internal static DownloadUnavailableException Unavailable(bool provider) => new(provider
        ? "云盘直链极慢或反复断流，已保留下载进度。可切换线路或关闭系统代理后重试。"
        : "无法获取下载直链，云端繁忙或网络不可用。请稍后重试或打开 Launcher Doctor 体检。");
}
