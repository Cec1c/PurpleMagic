using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Dnf90.Launcher;
using ServerS5A3;

internal static class DirectLinkChecks
{
    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> call) : HttpMessageHandler
    { protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken c) => call(r, c); }
    private sealed class UnreadContent(int size) : HttpContent
    {
        internal int Reads;
        protected override bool TryComputeLength(out long length) { length = size; return true; }
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) { Reads++; throw new Exception("origin body was read"); }
    }
    private sealed class DripStream(byte[] prefix, bool failImmediately = false) : Stream
    {
        private int position;
        internal bool Cancelled;
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (position < prefix.Length) { var n = Math.Min(buffer.Length, prefix.Length - position); prefix.AsMemory(position, n).CopyTo(buffer); position += n; return n; }
            if (failImmediately) throw new IOException("synthetic connection reset");
            try { await Task.Delay(Timeout.Infinite, cancellationToken); return 0; }
            catch (OperationCanceledException) { Cancelled = true; throw; }
        }
        public override bool CanRead => true; public override bool CanSeek => false; public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException(); public override long Position { get => position; set => throw new NotSupportedException(); }
        public override void Flush() { } public override int Read(byte[] b, int o, int n) => throw new NotSupportedException();
        public override long Seek(long o, SeekOrigin x) => throw new NotSupportedException(); public override void SetLength(long n) => throw new NotSupportedException();
        public override void Write(byte[] b, int o, int n) => throw new NotSupportedException();
    }
    private static HttpResponseMessage Redirect() { var r = new HttpResponseMessage(HttpStatusCode.TemporaryRedirect); r.Headers.Location = new("https://cdn.baidupcs.com/fixture?signature=must-not-leak"); return r; }
    private static DownloadTiming Fast => new() { Delay = (_, ct) => Task.Delay(1, ct) };
    internal static async Task Run(string temp, Action<bool, string> check)
    {
        var root = new PlayerProfile("https://direct.example.test", new('a', 64), "", "", "127.0.0.1", 7001, new('b', 64), new('c', 64), "");
        var data = Enumerable.Range(0, 1024 * 1024).Select(i => (byte)i).ToArray();
        var release = new BundleRelease("1.2.0", root.ApiUrl + LauncherBuild.ChannelPath + "bundles/" + Trust.Digest(data) + ".zip", data.Length, Trust.Digest(data));
        string Cache() { var path = Path.Combine(temp, "directlink-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(path); return path; }
        bool Origin(HttpRequestMessage r) => r.RequestUri!.Host == "direct.example.test";
        HttpResponseMessage Payload(HttpRequestMessage r) {
            var offset = (int)(r.Headers.Range?.Ranges.Single().From ?? 0);
            var response = new HttpResponseMessage(offset == 0 ? HttpStatusCode.OK : HttpStatusCode.PartialContent) { Content = new ByteArrayContent(data[offset..]) };
            if (offset > 0) response.Content.Headers.ContentRange = new(offset, data.Length - 1, data.Length);
            return response;
        }
        LauncherBundleDownloader Client(PlayerProfile profile, Func<HttpRequestMessage, HttpResponseMessage> action, DownloadTiming? timing = null) =>
            new(profile, new Handler((r, _) => Task.FromResult(action(r))), timing: timing ?? Fast);
        async Task<IOException> Fails(Func<Task> action) { try { await action(); } catch (IOException e) { return e; } throw new Exception("download unexpectedly succeeded"); }

        foreach (var json in new[] { "{}", "{\"DownloadTransportPolicy\":null}" }) {
            var profile = JsonSerializer.Deserialize(json, CoreJson.Default.PlayerProfile)!;
            check(profile.DownloadTransportPolicy == "" && !profile.RequiresCloudRedirect(), "missing/null policy remains compatible under source-generated JSON");
        }
        var locked = root with { DownloadTransportPolicy = "cloud-only" };
        check(locked.RequiresCloudRedirect(root) && root.RequiresCloudRedirect(locked), "trusted root and signed profile combine by tightening only");
        foreach (var bad in new[] { "unknown", "CLOUD-ONLY", " cloud-only" }) {
            try { using var engine = new LauncherEngine(root with { DownloadTransportPolicy = bad }, Cache()); throw new Exception("unknown policy accepted"); }
            catch (InvalidDataException) { check(true, "unknown transport policy fails closed at launcher startup"); }
        }
        foreach (var status in new[] { HttpStatusCode.OK, HttpStatusCode.PartialContent }) {
            var reads = new List<UnreadContent>(); var calls = 0; var cache = Cache();
            using var client = Client(locked, r => { calls++; var content = new UnreadContent(data.Length); reads.Add(content); return new(status) { Content = content }; });
            var error = await Fails(() => client.Download(release, cache, null, default));
            check(calls == 6 && reads.All(c => c.Reads == 0) && Directory.GetFiles(cache, "*.part").Length == 0,
                "cloud-only rejects origin " + (int)status + " before reading response bytes or creating a partial file");
            check(error.Message.Contains("Launcher Doctor") && !error.Message.Contains("signature"), "policy rejection ends with a bounded safe network message");
            var file = new ContentFile("DNF.exe", data.Length, Trust.Digest(data), true, "none", "", 0);
            var content = new ContentRelease("1", "fixture", "stable", 1, new('d', 64), root.ApiUrl, root.CertificateSha256, [file]);
            var partial = Path.Combine(cache, "content.part");
            await Fails(() => client.DownloadContent(content, file, partial, null, default));
            check(calls == 12 && reads.All(c => c.Reads == 0) && !File.Exists(partial), "cloud-only content update also rejects origin bytes before body access");
        }
        var pauses = new List<TimeSpan>(); var origins = 0;
        using (var client = Client(root, r => {
            check(r.Headers.Contains(LauncherBundleDownloader.CapabilityHeader) && r.Headers.Contains(LauncherBundleDownloader.CloudCapabilityHeader) && !r.Headers.Contains("X-DNF90-Refresh-Link"), "gateway retry retains capabilities without forcing provider refresh");
            if (++origins > 2) return Payload(r);
            var response = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            response.Headers.RetryAfter = new(TimeSpan.FromSeconds(origins == 1 ? 3 : 60)); return response;
        }, new() { Delay = (delay, _) => { pauses.Add(delay); return Task.CompletedTask; } }))
            check(File.ReadAllBytes(await client.Download(release, Cache(), null, default)).SequenceEqual(data), "public origin 200 remains usable after gateway retries");
        check(pauses.Count == 2 && pauses[0] >= TimeSpan.FromSeconds(3) && pauses[1] >= TimeSpan.FromSeconds(60), "Retry-After 3 and 60 are lower bounds, never capped to ten seconds");
        var now = DateTimeOffset.UtcNow;
        check(DownloadTiming.RetryAfter(new(now.AddSeconds(60)), now) == TimeSpan.FromSeconds(60) && DownloadTiming.RetryAfter(new(now.AddSeconds(-1)), now) == TimeSpan.Zero,
            "HTTP-date Retry-After uses the earliest allowed instant");
        check(DownloadTiming.RetryDelay(TimeSpan.FromSeconds(60), 1, -1) == TimeSpan.FromSeconds(60) && DownloadTiming.RetryDelay(null, 1, 1) >= TimeSpan.FromSeconds(1), "jitter cannot subtract time and missing Retry-After uses local backoff");
        origins = 0;
        using (var client = Client(root, _ => { origins++; var response = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable); response.Headers.RetryAfter = new(TimeSpan.FromSeconds(121)); return response; }))
            await Fails(() => client.Download(release, Cache(), null, default));
        check(origins == 1, "over-budget Retry-After terminates without an early retry");
        using (var cancel = new CancellationTokenSource()) {
            origins = 0;
            using var client = Client(root, _ => { origins++; return new(HttpStatusCode.ServiceUnavailable); }, new() { Delay = (_, token) => { cancel.Cancel(); return Task.Delay(Timeout.Infinite, token); } });
            try { await client.Download(release, Cache(), null, cancel.Token); throw new Exception("cancel ignored"); }
            catch (OperationCanceledException) { check(origins == 1, "cancellation during Retry-After wait never issues another request"); }
        }
        origins = 0; var providers = 0;
        using (var client = Client(locked, r => {
            if (Origin(r)) {
                origins++; check(r.Headers.Contains("X-DNF90-Refresh-Link") == (origins == 2), "only provider failure, not subsequent gateway 503, requests refresh");
                return origins == 2 ? new(HttpStatusCode.ServiceUnavailable) : Redirect();
            }
            return ++providers == 1 ? new(HttpStatusCode.Forbidden) : Payload(r);
        })) check(File.ReadAllBytes(await client.Download(release, Cache(), null, default)).SequenceEqual(data), "cloud-only obtains valid provider bytes after rational refresh");

        foreach (var rate in new[] { 16, 32, 64 }) {
            var window = new DownloadRateWindow(new()); var triggered = false;
            for (var second = 0; second <= 26; second++) {
                var slow = window.Observe(TimeSpan.FromSeconds(second), (long)rate * 1024 * second, 1024 * 1024);
                if (second < 25) check(!slow, "warmup plus full sliding window cannot cancel early");
                triggered |= slow;
            }
            check(triggered == (rate == 16), "monotonic rate window handles " + rate + " KiB/s threshold");
        }
        var burst = new DownloadRateWindow(new()); var tail = new DownloadRateWindow(new());
        for (var second = 0; second <= 40; second++) {
            check(!burst.Observe(TimeSpan.FromSeconds(second), second / 5 * 5L * 64 * 1024, 1024 * 1024), "chunk bursts above average threshold are not mistaken for stalls");
            check(!tail.Observe(TimeSpan.FromSeconds(second), second, 512 * 1024), "small remaining tail is exempt from low-speed switching");
        }
        var fastMonitor = Fast with { Warmup = TimeSpan.FromMilliseconds(30), Window = TimeSpan.FromMilliseconds(100), Interval = TimeSpan.FromMilliseconds(10) };
        DripStream? stalled = null; origins = 0; var resumed = false;
        using (var client = Client(locked, r => {
            if (Origin(r)) { origins++; if (origins > 1) check(r.Headers.Contains("X-DNF90-Refresh-Link"), "watchdog retry requests a new cloud link"); return Redirect(); }
            if (origins > 1) { resumed = r.Headers.Range?.Ranges.Single().From == 1; return Payload(r); }
            stalled = new(data[..1]); var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(stalled) }; response.Content.Headers.ContentLength = data.Length; return response;
        }, fastMonitor)) check(File.ReadAllBytes(await client.Download(release, Cache(), null, default)).SequenceEqual(data) && stalled!.Cancelled && resumed,
            "periodic watchdog actively cancels blocked ReadAsync and resumes Range 206 with correct hash");
        var large = new byte[6 * 1024 * 1024];
        var largeRelease = release with { Size = large.Length, Sha256 = Trust.Digest(large), Url = root.ApiUrl + LauncherBuild.ChannelPath + "bundles/" + Trust.Digest(large) + ".zip" };
        foreach (var slow in new[] { false, true }) {
            origins = 0; var cache = Cache();
            using var client = Client(locked, r => {
                if (Origin(r)) { origins++; return Redirect(); }
                var offset = (int)(r.Headers.Range?.Ranges.Single().From ?? 0);
                var response = new HttpResponseMessage(offset == 0 ? HttpStatusCode.OK : HttpStatusCode.PartialContent) { Content = new StreamContent(new DripStream(new byte[256 * 1024], !slow)) };
                if (offset > 0) response.Content.Headers.ContentRange = new(offset, large.Length - 1, large.Length);
                response.Content.Headers.ContentLength = large.Length - offset; return response;
            }, fastMonitor);
            await Fails(() => client.Download(largeRelease, cache, null, default));
            check(origins == (slow ? 6 : 20) && new FileInfo(Directory.GetFiles(cache, "*.part").Single()).Length == origins * 256L * 1024,
                slow ? "six low-speed switches remain bounded even with meaningful progress" : "twenty total attempts remain bounded despite repeated 256 KiB progress");
        }
        origins = 0; var retained = Cache();
        using (var client = Client(locked, r => {
            if (Origin(r)) { origins++; return Redirect(); }
            var offset = (int)(r.Headers.Range?.Ranges.Single().From ?? 0);
            var response = new HttpResponseMessage(offset == 0 ? HttpStatusCode.OK : HttpStatusCode.PartialContent) { Content = new StreamContent(new DripStream(data.AsSpan(offset, 1).ToArray())) };
            if (offset > 0) response.Content.Headers.ContentRange = new(offset, data.Length - 1, data.Length);
            response.Content.Headers.ContentLength = data.Length - offset; return response;
        }, fastMonitor)) {
            var error = await Fails(() => client.Download(release, retained, null, default));
            check(origins == 6 && new FileInfo(Directory.GetFiles(retained, "*.part").Single()).Length == 6 && error.Message.Contains("直链极慢") && !error.Message.Contains("signature"),
                "one-byte drips exhaust bounded attempts while retaining progress and a safe network error");
        }
    }
}
