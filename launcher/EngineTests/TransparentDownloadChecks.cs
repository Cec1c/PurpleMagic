using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Net.Sockets;
using System.Text.Json;
using Dnf90.Launcher;
using Dnf90.Launcher.Diagnostics;
using ServerS5A3;

internal static class TransparentDownloadChecks
{
    private const int Block = 4 * 1024 * 1024;
    private static readonly PlayerProfile Root = new("https://downloads.example.test", "", "", "", "127.0.0.1", 7001, new('b', 64), new('c', 64), "");
    private static bool Gateway(HttpRequestMessage r) => r.RequestUri!.Host == "downloads.example.test";
    private static DownloadTiming Fast => new() { Delay = (_, ct) => Task.Delay(1, ct) };
    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> action) : HttpMessageHandler
    { protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct) => action(r, ct); }
    private static HttpResponseMessage Redirect(string host = "cloudcube.wuxi.cn", int generation = 1, string? provider = null)
    {
        var response = new HttpResponseMessage(HttpStatusCode.TemporaryRedirect);
        response.Headers.Location = new($"https://{host}/generation-{generation}?signature=fixture");
        response.Headers.Add("X-DNF90-Cloud-Provider-Used", provider ?? (CloudHostPolicy.IsBaiduHost(host) ? "baidu" : "openlist"));
        return response;
    }
    private static byte[] Data(int length, int seed = 7) { var data = new byte[length]; new Random(seed).NextBytes(data); return data; }
    private static ContentRelease Release(byte[] data, string path = "DNF.exe") => new("fixture", "fixture", "stable", 1, new('d', 64), Root.ApiUrl, "",
        [new(path, data.Length, Trust.Digest(data), true, "none", "", 0)]);
    private static HttpResponseMessage Payload(HttpRequestMessage r, byte[] data, bool full = false)
    {
        var range = full ? null : r.Headers.Range?.Ranges.Single();
        var from = checked((int)(range?.From ?? 0)); var to = checked((int)(range?.To ?? data.Length - 1));
        var response = new HttpResponseMessage(range is null ? HttpStatusCode.OK : HttpStatusCode.PartialContent) {
            Content = new ByteArrayContent(data, from, to - from + 1)
        };
        if (range is not null) response.Content.Headers.ContentRange = new(from, to, data.Length);
        return response;
    }
    private static LauncherBundleDownloader Client(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handle,
        DownloadEngineOptions? options = null, DownloadSession? session = null, DownloadTiming? timing = null) =>
        new(Root, new Handler(handle), timing: timing ?? Fast, options: options, session: session);
    private static Task<HttpResponseMessage> Ready(HttpResponseMessage response) => Task.FromResult(response);
    private static async Task<Exception> Fails(Func<Task> action)
    {
        try { await action(); } catch (Exception e) when (e is IOException or InvalidDataException or OperationCanceledException) { return e; }
        throw new Exception("Expected transfer failure");
    }
    private sealed class WaitingStream(TaskCompletionSource entered) : Stream
    {
        internal bool Closed, Cancelled;
        private bool first = true;
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            if (first) { first = false; buffer.Span[..128].Clear(); entered.TrySetResult(); return 128; }
            try { await Task.Delay(Timeout.Infinite, ct); return 0; }
            catch (OperationCanceledException) { Cancelled = true; throw; }
        }
        protected override void Dispose(bool disposing) { Closed = true; base.Dispose(disposing); }
        public override bool CanRead => true; public override bool CanSeek => false; public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException(); public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] b, int o, int n) => throw new NotSupportedException();
        public override long Seek(long o, SeekOrigin s) => throw new NotSupportedException();
        public override void SetLength(long n) => throw new NotSupportedException();
        public override void Write(byte[] b, int o, int n) => throw new NotSupportedException();
    }
    private sealed class BodyStream(byte[] bytes, Action? closed = null) : Stream
    {
        private readonly MemoryStream input = new(bytes);
        private bool disposed;
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) => input.ReadAsync(buffer, ct);
        protected override void Dispose(bool disposing) { if (!disposed) { disposed = true; input.Dispose(); closed?.Invoke(); } base.Dispose(disposing); }
        public override bool CanRead => true; public override bool CanSeek => false; public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException(); public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] b, int o, int n) => input.Read(b, o, n);
        public override long Seek(long o, SeekOrigin s) => throw new NotSupportedException();
        public override void SetLength(long n) => throw new NotSupportedException();
        public override void Write(byte[] b, int o, int n) => throw new NotSupportedException();
    }
    private static HttpResponseMessage Waiting(HttpRequestMessage request, int size, WaitingStream stream)
    {
        var from = request.Headers.Range?.Ranges.Single().From ?? 0;
        var to = request.Headers.Range?.Ranges.Single().To ?? size - 1;
        var response = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new StreamContent(stream) };
        response.Content.Headers.ContentRange = new(from, to, size);
        response.Content.Headers.ContentLength = to - from + 1; return response;
    }
    private static void SeedMap(string partial, byte[] data, int[] done)
    {
        using (var file = new FileStream(partial, FileMode.Create, FileAccess.Write)) {
            file.SetLength(data.Length);
            foreach (var index in done) { file.Position = (long)index * Block; file.Write(data, index * Block, Math.Min(Block, data.Length - index * Block)); }
        }
        File.WriteAllBytes(partial + ".chunks", JsonSerializer.SerializeToUtf8Bytes(new ChunkReceipt(Trust.Digest(data), data.Length, Block, done), ChunkJson.Default.ChunkReceipt));
    }
    internal static async Task Run(string root, Action<bool, string> check)
    {
        root = Path.Combine(root, "transparent-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        await UserErrors(root, check);
        string Partial() => Path.Combine(root, Guid.NewGuid().ToString("N") + ".part");
        var data = Data(5 * Block); var release = Release(data); var file = release.Files[0];
        var defaults = JsonSerializer.Deserialize("{}", WireJson.Default.Preferences)!;
        check(defaults.DownloadSourcePreference == "auto" && !defaults.UseSystemProxyForCloudDownload, "legacy preferences default to auto and proxy off");
        check(LauncherEngine.FormatUserError(new DownloadUnavailableException("请选择备用线路")) == "请选择备用线路", "download network guidance reaches UI instead of generic filesystem error");
        var meter = new DownloadProgressMeter(null);
        meter.Observe(Block, "", countDelta: false); meter.Observe(2L * Block, "", countDelta: false); meter.Observe(2L * Block + 128, "");
        check(meter.BytesReceived == 128, "resume/cache baselines never inflate network throughput");
        using (var gateway = CloudHttpFactory.Gateway(Root))
        using (var cloud = CloudHttpFactory.Cloud(true))
        using (var directCloud = CloudHttpFactory.Cloud(false)) {
            check(!gateway.UseProxy && cloud.UseProxy && ReferenceEquals(cloud.Proxy, HttpClient.DefaultProxy) && !directCloud.UseProxy, "proxy option is isolated from gateway");
            check(new[] { gateway, cloud, directCloud }.All(h => !h.AllowAutoRedirect && !h.UseCookies && h.Credentials is null && h.DefaultProxyCredentials is null && h.AutomaticDecompression == DecompressionMethods.None), "both handlers disable redirects cookies credentials and decompression");
            check(cloud.ConnectCallback is not null && gateway.ConnectCallback is null && cloud.SslOptions.RemoteCertificateValidationCallback is null, "cloud uses IPv4 connector and system TLS; gateway has independent pinning");
        }
        check(CloudHttpFactory.GatewayCertificateAllowed(Root, null, SslPolicyErrors.None) && !CloudHttpFactory.GatewayCertificateAllowed(Root, null, SslPolicyErrors.RemoteCertificateChainErrors), "empty pin preserves system trust validation");
        check(!CloudHttpFactory.GatewayCertificateAllowed(Root with { CertificateSha256 = new('a', 64) }, null, SslPolicyErrors.None), "nonempty pin rejects missing certificate");
        using (var listener = new TcpListener(IPAddress.Loopback, 0)) {
            listener.Start(); var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var accept = listener.AcceptTcpClientAsync(timeout.Token);
            await using var connection = await CloudHttpFactory.Connect(new DnsEndPoint("localhost", port), timeout.Token);
            using var peer = await accept;
            check(peer.Client.RemoteEndPoint is IPEndPoint { AddressFamily: AddressFamily.InterNetwork }, "connector uses supplied proxy endpoint and prefers IPv4");
        }
        foreach (var route in new[] {
            (Host: "cloudcube.wuxi.cn", Provider: "openlist", Limit: 4),
            (Host: "cdn.baidupcs.com", Provider: "baidu", Limit: 2),
            (Host: "cloudcube.wuxi.cn", Provider: "backup-openlist", Limit: 4),
        }) {
            var calls = 0; var active = 0; var peak = 0; var chunks = 0;
            using var client = Client(async (r, ct) => {
                if (Gateway(r)) { calls++; return Redirect(route.Host, provider: route.Provider); }
                check(!r.Headers.Contains("X-DNF90-Cloud-Provider") && !r.Headers.Contains("X-DNF90-Refresh-Link"), "provider receives no negotiation or refresh headers");
                var count = Interlocked.Increment(ref active); int previous;
                do { previous = peak; } while (count > previous && Interlocked.CompareExchange(ref peak, count, previous) != previous);
                try { await Task.Delay(35, ct); Interlocked.Increment(ref chunks); return Payload(r, data); }
                finally { Interlocked.Decrement(ref active); }
            });
            var path = Partial(); await client.DownloadContent(release, file, path, null, default);
            check(await SafeFiles.Matches(path, file.Length, file.Sha256) && calls == 1 && chunks == 5 && peak == route.Limit, "one link and real chunk concurrency " + route.Provider + ": " + route.Limit);
            check(!File.Exists(path + ".chunks"), "bitmap removed only after complete hash verification");
        }
        {
            var path = Partial(); SeedMap(path, data, [0, 2]); var requested = new List<long>(); var reported = new List<long>();
            using var client = Client((r, _) => { if (Gateway(r)) return Ready(Redirect()); lock (requested) requested.Add(r.Headers.Range!.Ranges.Single().From!.Value); return Ready(Payload(r, data)); });
            await client.DownloadContent(release, file, path, reported.Add, default);
            check(requested.Order().SequenceEqual(new long[] { Block, 3L * Block, 4L * Block }) && reported[0] == 2L * Block, "cross-instance noncontiguous bitmap resumes holes and never counts preallocation");
        }
        foreach (var invalid in new[] { "bad-json", "wrong-hash", "wrong-size", "wrong-block", "out-of-range", "duplicate", "missing-part", "short-part" }) {
            var path = Partial(); SeedMap(path, data, [0]);
            var receipt = new ChunkReceipt(file.Sha256, file.Length, Block, [0]);
            switch (invalid) {
                case "bad-json": File.WriteAllText(path + ".chunks", "broken"); break;
                case "wrong-hash": receipt = receipt with { BlobSha256 = new('a', 64) }; break;
                case "wrong-size": receipt = receipt with { BlobLength = data.Length - 1 }; break;
                case "wrong-block": receipt = receipt with { ChunkSize = 1024 }; break;
                case "out-of-range": receipt = receipt with { Completed = [9] }; break;
                case "duplicate": receipt = receipt with { Completed = [0, 0] }; break;
                case "missing-part": File.Delete(path); break;
                case "short-part": using (var f = File.OpenWrite(path)) f.SetLength(7); break;
            }
            if (invalid != "bad-json") File.WriteAllBytes(path + ".chunks", JsonSerializer.SerializeToUtf8Bytes(receipt, ChunkJson.Default.ChunkReceipt));
            long first = -1;
            using var client = Client((r, _) => { if (Gateway(r)) return Ready(Redirect()); Interlocked.CompareExchange(ref first, r.Headers.Range!.Ranges.Single().From!.Value, -1); return Ready(Payload(r, data)); });
            await client.DownloadContent(release, file, path, null, default);
            check(first == 0 && await SafeFiles.Matches(path, file.Length, file.Sha256), "invalid bitmap safely restarts: " + invalid);
        }
        {
            var path = Partial(); await File.WriteAllBytesAsync(path, data[..12345]); var resumed = false;
            using var client = Client((r, _) => { if (Gateway(r)) return Ready(Redirect()); resumed = r.Headers.Range!.Ranges.Single() is { From: 12345, To: null }; return Ready(Payload(r, data)); });
            await client.DownloadContent(release, file, path, null, default);
            check(resumed && await SafeFiles.Matches(path, file.Length, file.Sha256), "old partial without bitmap resumes continuous prefix as single stream");
        }
        {
            var path = Partial(); SeedMap(path, data, [0, 2]);
            using var client = Client((r, _) => Ready(Gateway(r) ? Redirect() : Payload(r, data, full: true)));
            await client.DownloadContent(release, file, path, null, default);
            check(await SafeFiles.Matches(path, file.Length, file.Sha256) && !File.Exists(path + ".chunks"), "valid full 200 overwrites noncontiguous preallocated data from zero");
        }
        {
            var path = Partial(); var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); var stream = new WaitingStream(entered); var safeFallback = false;
            using var client = Client(async (r, ct) => {
                if (Gateway(r)) return Redirect();
                var range = r.Headers.Range!.Ranges.Single();
                if (range.To is null) { safeFallback = stream.Closed && stream.Cancelled && range.From == Block && new FileInfo(path).Length == Block; return Payload(r, data); }
                if (range.From == Block) return Waiting(r, data.Length, stream);
                if (range.From == 2L * Block) { await entered.Task.WaitAsync(ct); return Payload(r, data, full: true); }
                return Payload(r, data);
            });
            await client.DownloadContent(release, file, path, null, default);
            check(safeFallback && await SafeFiles.Matches(path, file.Length, file.Sha256), "200 downgrade joins active writer before prefix truncation and single stream");
        }
        {
            var path = Partial(); var origins = 0; var failures = 0; var all = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var client = Client(async (r, ct) => {
                if (Gateway(r)) { var gen = ++origins; check(r.Headers.Contains("X-DNF90-Refresh-Link") == (gen > 1), "single-flight generation refresh flag"); return Redirect(generation: gen); }
                if (r.RequestUri!.AbsolutePath == "/generation-1" && r.Headers.Range!.Ranges.Single().From > 0) {
                    if (Interlocked.Increment(ref failures) == 4) all.TrySetResult();
                    await all.Task.WaitAsync(ct); return new(HttpStatusCode.Forbidden);
                }
                return Payload(r, data);
            });
            await client.DownloadContent(release, file, path, null, default);
            check(failures == 4 && origins == 2 && await SafeFiles.Matches(path, file.Length, file.Sha256), "four same-generation 403 responses cause exactly one gateway refresh");
        }
        {
            var path = Partial(); var origins = 0; var refreshing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var cancel = new CancellationTokenSource();
            using var client = Client(async (r, ct) => {
                if (Gateway(r)) { if (++origins == 2) { refreshing.TrySetResult(); await Task.Delay(Timeout.Infinite, ct); } return Redirect(); }
                return r.Headers.Range!.Ranges.Single().From == 0 ? Payload(r, data) : new(HttpStatusCode.Forbidden);
            });
            var transfer = client.DownloadContent(release, file, path, null, cancel.Token);
            await refreshing.Task.WaitAsync(TimeSpan.FromSeconds(5)); cancel.Cancel();
            check(await Fails(() => transfer.WaitAsync(TimeSpan.FromSeconds(5))) is OperationCanceledException && File.Exists(path + ".chunks"), "cancellation during refresh releases waiters and retains bitmap");
            using var resumed = Client((r, _) => Ready(Gateway(r) ? Redirect() : Payload(r, data)));
            await resumed.DownloadContent(release, file, path, null, default);
            check(await SafeFiles.Matches(path, file.Length, file.Sha256), "new downloader resumes cancelled refresh without held lock");
        }
        foreach (var malformed in new[] { "range", "encoding", "overlong" }) {
            var path = Partial();
            using var client = Client((r, _) => {
                if (Gateway(r)) return Ready(Redirect());
                var response = Payload(r, data);
                if (r.Headers.Range!.Ranges.Single().From == Block) {
                    if (malformed == "range") response.Content.Headers.ContentRange = new(Block + 1, 2L * Block, data.Length);
                    if (malformed == "encoding") response.Content.Headers.ContentEncoding.Add("gzip");
                    if (malformed == "overlong") response.Content.Headers.ContentLength = Block + 1;
                }
                return Ready(response);
            });
            var error = await Fails(() => client.DownloadContent(release, file, path, null, default));
            check(error is InvalidDataException && !File.Exists(path) && !File.Exists(path + ".chunks"), "later chunk integrity failure is terminal and cleans both files: " + malformed);
        }
        await Routing(root, data, check);
        await Recovery(root, data, check);
        await Queue(root, check);
        var recovery = new DownloadRecoveryWindow(); var reset = false;
        for (var s = 1; s <= 10; s++) { var result = recovery.Observe(TimeSpan.FromSeconds(s), s * 128L * 1024); if (s < 10) check(!result, "recovery requires ten continuous healthy seconds"); reset |= result; }
        check(reset, "aggregate recovered speed clears consecutive counters");
        var fields = DiagnosticService.TransferFields(new("/private/name?signature=fixture", "primary", "https://cdn.example.test/path?signature=fixture", true, 4800, 2, 3, "complete"));
        check(fields["file"].Reason == "resource" && fields["provider_host"].Reason == "" && fields["retries"].Value == 3, "diagnostic summary excludes paths query strings and credentials before queueing");
    }
    private static async Task UserErrors(string root, Action<bool,string> check)
    {
        check(LauncherEngine.FormatUserError(new IOException("下载暂存空间不足。"))=="下载暂存空间不足。", "managed Chinese disk guidance reaches UI unchanged");
        foreach(var code in new[]{32,33,39,112}) {
            var error=new IOException("fixture system IO",unchecked((int)0x80070000)|code);
            check(LauncherEngine.FormatUserError(error)==LaunchErrors.Win32(code is 39 or 112?112:code), "native file error guidance: "+code);
        }
        check(LauncherEngine.FormatUserError(new IOException("io")).StartsWith("文件无法读写"), "unclassified English IO keeps filesystem fallback");
        var data=Data(1024); var release=Release(data);
        foreach(var code in new[]{32,33,39,112}) {
            var session=new DownloadSession();var calls=0;DownloadSummary? summary=null;
            using var client=Client((r,_)=> {
                if(Gateway(r))return Ready(Redirect());
                calls++;return Ready(Payload(r,data));
            },new(){Summary=value=>summary=value},session);
            var error=await Fails(()=>client.DownloadContent(release,release.Files[0],Path.Combine(root,"local-"+code+".part"),bytes=> { if(bytes>0)throw new IOException("private-path?signature=private-fixture",unchecked((int)0x80070000)|code); },default));
            check(calls==1&&summary?.Retries==0&&session.Select("auto",release.Files[0].Sha256,data.Length)=="auto",
                "local storage IO does not retry or switch provider: "+code);
            check(error.HResult==(unchecked((int)0x80070000)|code)&&error.InnerException is null&&
                !error.Message.Contains("private")&&LauncherEngine.FormatUserError(error)==LaunchErrors.Win32(code is 39 or 112?112:code),
                "real content transfer preserves local IO HRESULT and exposes only safe guidance: "+code);
        }
        foreach(var kind in new[]{"connection","interrupted","timeout"}) {
            using var client=Client(async (r,ct)=> {
                if(Gateway(r))return Redirect();
                if(kind=="connection")throw new HttpRequestException("https://cloudcube.wuxi.cn/file?signature=private-fixture");
                if(kind=="timeout") {await Task.Delay(Timeout.Infinite,ct);throw new Exception("unreachable");}
                var response=Payload(r,data);response.Content=new StreamContent(new BodyStream([]));
                response.Content.Headers.ContentLength=data.Length;return response;
            },timing:new(){Budget=TimeSpan.FromMilliseconds(250),Delay=(_,ct)=>Task.Delay(1,ct)});
            var error=await Fails(()=>client.DownloadContent(release,release.Files[0],Path.Combine(root,kind+".part"),null,default));
            var message=LauncherEngine.FormatUserError(error);
            check(error is DownloadUnavailableException&&message==error.Message&&message.Contains("云")&&
                !message.Contains("文件无法读写")&&!message.Contains("signature")&&error.InnerException is null,
                "real content transfer keeps safe Chinese network guidance: "+kind);
        }
    }
    private static async Task Recovery(string root, byte[] data, Action<bool, string> check)
    {
        var release = Release(data); var file = release.Files[0];
        var path = Path.Combine(root, "last-chunk.part"); SeedMap(path, data, [0, 1, 2, 3]);
        using (var cancel = new CancellationTokenSource())
        using (var client = Client((r, _) => {
            if (Gateway(r)) return Ready(Redirect());
            var response = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new StreamContent(new BodyStream(data[(4 * Block)..], cancel.Cancel)) };
            response.Content.Headers.ContentRange = new(4L * Block, data.Length - 1, data.Length); return Ready(response);
        })) {
            var error = await Fails(() => client.DownloadContent(release, file, path, null, cancel.Token));
            check(error is OperationCanceledException && ChunkMap.Load(path, file.Sha256, file.Length)!.Missing().Length == 0,
                "cancel after last durable block retains complete bitmap until full hash verification");
        }
        using (var resumed = Client((_, _) => throw new Exception("complete map should not contact network"))) {
            await resumed.DownloadContent(release, file, path, null, default);
            check(!File.Exists(path + ".chunks") && await SafeFiles.Matches(path, file.Length, file.Sha256), "complete bitmap resumes with hash verification and no network");
        }
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); var count = 0;
        var waiting = new WaitingStream(blocked); path = Path.Combine(root, "merged-map.part"); SeedMap(path, data, [0]);
        using (var cancel = new CancellationTokenSource())
        using (var client = Client((r, _) => {
            if (Gateway(r)) return Ready(Redirect());
            var index = (int)(r.Headers.Range!.Ranges.Single().From!.Value / Block);
            if (index == 4) return Ready(Waiting(r, data.Length, waiting));
            var response = new HttpResponseMessage(HttpStatusCode.PartialContent) {
                Content = new StreamContent(new BodyStream(data[(index * Block)..((index + 1) * Block)], () => { if (Interlocked.Increment(ref count) == 3) closed.TrySetResult(); }))
            };
            response.Content.Headers.ContentRange = new((long)index * Block, (long)(index + 1) * Block - 1, data.Length); return Ready(response);
        })) {
            var running = client.DownloadContent(release, file, path, null, cancel.Token);
            await Task.WhenAll(blocked.Task, closed.Task).WaitAsync(TimeSpan.FromSeconds(5)); cancel.Cancel(); await Fails(() => running);
            check(waiting.Closed && waiting.Cancelled && ChunkMap.Load(path, file.Sha256, file.Length)!.Missing().SequenceEqual(new[] { 4 }),
                "concurrent durable block completions merge bitmap without losing bits; cancel joins writer");
        }
        var invalidPath = Path.Combine(root, "overlong-body.part");
        using (var client = Client((r, _) => {
            if (Gateway(r)) return Ready(Redirect());
            if (r.Headers.Range!.Ranges.Single().From != Block) return Ready(Payload(r, data));
            var response = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new StreamContent(new BodyStream(new byte[Block + 1])) };
            response.Content.Headers.ContentRange = new(Block, 2L * Block - 1, data.Length); return Ready(response);
        })) {
            check(await Fails(() => client.DownloadContent(release, file, invalidPath, null, default)) is InvalidDataException && !File.Exists(invalidPath),
                "actual overlong chunk body is rejected even without Content-Length");
        }
        var corrupted = (byte[])data.Clone(); corrupted[Block + 5] ^= 0xff;
        using (var client = Client((r, _) => Ready(Gateway(r) ? Redirect() : Payload(r, corrupted)))) {
            check(await Fails(() => client.DownloadContent(release, file, invalidPath, null, default)) is InvalidDataException && !File.Exists(invalidPath + ".chunks"),
                "all valid ranges still require full signed SHA256 and clean up corrupt payload");
        }
        var origins = 0; var active = new int[4]; var peaks = new int[4];
        var bigger = Data(7 * Block, 11); var next = Release(bigger);
        using (var client = Client(async (r, ct) => {
            if (Gateway(r)) { var gen = ++origins; check(r.Headers.GetValues("X-DNF90-Cloud-Provider").Single() == (gen == 3 ? "backup" : "auto"), "provider selection changes after two primary failures"); return Redirect(gen == 3 ? "cdn.baidupcs.com" : "cloudcube.wuxi.cn", gen); }
            var genNow = origins; var index = r.Headers.Range!.Ranges.Single().From!.Value / Block;
            var current = Interlocked.Increment(ref active[genNow]); lock (peaks) peaks[genNow] = Math.Max(peaks[genNow], current);
            try { await Task.Delay(35, ct); return genNow < 3 && index >= genNow ? new(HttpStatusCode.Forbidden) : Payload(r, bigger); }
            finally { Interlocked.Decrement(ref active[genNow]); }
        })) {
            await client.DownloadContent(next, next.Files[0], Path.Combine(root, "switch-backup.part"), null, default);
            check(origins == 3 && peaks[1] == 4 && peaks[2] == 4 && peaks[3] == 2, "switching resolved backup host lowers real in-flight chunk limit to two");
        }
        var plain = Data(2 * Block, 13);
        using var compressed = new MemoryStream();
        using (var gzip = new System.IO.Compression.GZipStream(compressed, System.IO.Compression.CompressionLevel.Fastest, leaveOpen: true)) gzip.Write(plain);
        var blob = compressed.ToArray(); var blobHash = Trust.Digest(blob);
        var compressedFile = new ContentFile("Script.pvf", plain.Length, Trust.Digest(plain), true, "gzip", blobHash, blob.Length);
        var compressedRelease = Release(blob) with { Files = [compressedFile] };
        var cache = Path.Combine(root, "compressed-cache"); Directory.CreateDirectory(cache);
        var blobPath = Path.Combine(cache, blobHash + ".part"); SeedMap(blobPath, blob, [0, 2]);
        using (var delivery = Client((r, _) => Ready(Gateway(r) ? Redirect() : Payload(r, blob))))
        using (var http = ContentUpdater.Client(compressedRelease)) {
            var stage = Path.Combine(root, "compressed-stage");
            await ContentUpdater.PrepareFile(http, compressedRelease, compressedFile, cache, stage, null, default, delivery);
            check(await SafeFiles.Matches(stage, plain.Length, compressedFile.Sha256), "compressed bitmap uses blob hash/length then independently verifies staged plaintext");
        }
        var invalidHops = 0;
        using (var client = Client((r, _) => { invalidHops++; return Ready(Gateway(r) ? Redirect() : Redirect("unapproved.example.test")); }, new() { UseSystemProxyForCloud = true })) {
            check(await Fails(() => client.DownloadContent(release, file, Path.Combine(root, "malicious.part"), null, default)) is InvalidDataException && invalidHops == 2,
                "proxy option never permits an unapproved cloud redirect hop");
        }
    }
    private static async Task Routing(string root, byte[] data, Action<bool, string> check)
    {
        var small = data[..(1024 * 1024)]; var first = Release(small); var second = Release(Data(1024 * 1024, 8), "Script.pvf");
        var session = new DownloadSession(); var calls = new List<string>(); var primary = 0;
        using (var client = Client((r, _) => {
            if (Gateway(r)) {
                var preference = r.Headers.GetValues("X-DNF90-Cloud-Provider").Single(); calls.Add(preference);
                if (preference == "backup" && r.RequestUri!.AbsolutePath.EndsWith(first.Files[0].Sha256)) return Ready(new(HttpStatusCode.ServiceUnavailable));
                return Ready(Redirect(preference == "backup" ? "cdn.baidupcs.com" : "cloudcube.wuxi.cn"));
            }
            if (r.RequestUri!.Host == "cloudcube.wuxi.cn" && ++primary <= 2) return Ready(new(HttpStatusCode.Forbidden));
            return Ready(Payload(r, r.RequestUri!.Host == "cdn.baidupcs.com" ? Data(1024 * 1024, 8) : small));
        }, session: session)) {
            await client.DownloadContent(first, first.Files[0], Path.Combine(root, "route-first.part"), null, default);
            await client.DownloadContent(second, second.Files[0], Path.Combine(root, "route-second.part"), null, default);
        }
        check(calls.SequenceEqual(new[] { "auto", "auto", "backup", "primary", "backup" }), "two primary failures select backup; unavailable blob does not poison later files");
        check(new DownloadSession().Select("auto", first.Files[0].Sha256, small.Length) == "auto", "restarting launcher resets automatic sticky selection");
        var baiduSession = new DownloadSession(); var connectionFailures = 0;
        DownloadSummary? failedSummary = null;
        using (var cancel = new CancellationTokenSource())
        using (var client = Client((r, _) => {
            if (Gateway(r)) return Ready(Redirect("cdn.baidupcs.com"));
            connectionFailures++;
            throw new HttpRequestException("fixture connection failure before response headers");
        }, new() { Summary = summary => failedSummary = summary }, baiduSession, new() {
            Delay = (_, ct) => {
                if (connectionFailures == 2) cancel.Cancel();
                return Task.Delay(1, ct);
            }
        })) {
            var error = await Fails(() => client.DownloadContent(first, first.Files[0], Path.Combine(root, "baidu-connect.part"), null, cancel.Token));
            check(error is OperationCanceledException && connectionFailures == 2 && failedSummary?.Retries == 2,
                "backup connection failure fixture stops after two retries without response headers");
            check(failedSummary?.ProviderSlot == "backup" && failedSummary.ProviderHost == "cdn.baidupcs.com",
                "backup connection failures retain provider slot and host in download summary");
            check(baiduSession.Select("auto", second.Files[0].Sha256, second.Files[0].Length) == "primary",
                "two backup failures automatically switch later files back to primary");
        }
        var unavailableCalls = new List<string>();
        var unavailableSession = new DownloadSession(); unavailableSession.SwitchAutomaticRoute();
        using (var client = Client((r, _) => {
            if (Gateway(r)) {
                var preference = r.Headers.GetValues("X-DNF90-Cloud-Provider").Single(); unavailableCalls.Add(preference);
                return preference == "backup" ? Ready(new(HttpStatusCode.ServiceUnavailable)) : Ready(Redirect());
            }
            return Ready(Payload(r, small));
        }, session: unavailableSession)) {
            await client.DownloadContent(first, first.Files[0], Path.Combine(root, "symmetric-unavailable.part"), null, default);
            check(unavailableCalls.SequenceEqual(new[] { "backup", "primary" }), "a single-side 503 marks that file unavailable and immediately falls back to the other side");
        }
        var bothUnavailableCalls = new List<string>(); var bothUnavailableDelays = new List<TimeSpan>();
        var bothUnavailableSession = new DownloadSession(); bothUnavailableSession.SwitchAutomaticRoute();
        using (var client = Client((r, _) => {
            if (Gateway(r)) {
                var preference = r.Headers.GetValues("X-DNF90-Cloud-Provider").Single(); bothUnavailableCalls.Add(preference);
                if (preference is "backup" or "primary") {
                    var response = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                    response.Headers.RetryAfter = new(TimeSpan.FromSeconds(3)); return Ready(response);
                }
                return Ready(Redirect());
            }
            return Ready(Payload(r, small));
        }, session: bothUnavailableSession, timing: new() { Delay = (delay, _) => { bothUnavailableDelays.Add(delay); return Task.CompletedTask; } })) {
            await client.DownloadContent(first, first.Files[0], Path.Combine(root, "both-unavailable.part"), null, default);
            check(bothUnavailableCalls.SequenceEqual(new[] { "backup", "primary", "auto" }) && bothUnavailableDelays.Any(d => d >= TimeSpan.FromSeconds(3)),
                "both gateway sides unavailable fall back to auto and honor Retry-After");
        }
        foreach (var route in new[] {
            (Host: "cdn.baidupcs.com", Header: "openlist", Slot: "primary", Channel: "主线路"),
            (Host: "cloudcube.wuxi.cn", Header: "backup-openlist", Slot: "backup", Channel: "备用线路"),
            (Host: "cloudcube.wuxi.cn", Header: "r2", Slot: "primary", Channel: "主线路"),
        })
        {
            DownloadSummary? summary = null; var channels = new List<string>();
            using var client = Client((r, _) => Gateway(r)
                ? Ready(Redirect(route.Host, provider: route.Header))
                : Ready(Payload(r, small)), new() { Summary = value => summary = value, Progress = value => channels.Add(value.Channel) });
            await client.DownloadContent(first, first.Files[0], Path.Combine(root, "provider-header-" + route.Header + "-" + route.Slot + ".part"), null, default);
            check(summary?.ProviderSlot == route.Slot && channels.Contains(route.Channel), "provider response header selects accurate route slot and channel label: " + route.Header);
        }
        DownloadSummary? multiHeaderSummary = null;
        using (var client = Client((r, _) => {
            if (!Gateway(r)) return Ready(Payload(r, small));
            var response = Redirect("cloudcube.wuxi.cn", provider: "openlist");
            response.Headers.Add("X-DNF90-Cloud-Provider-Used", "r2"); return Ready(response);
        }, new() { Summary = value => multiHeaderSummary = value }))
            await client.DownloadContent(first, first.Files[0], Path.Combine(root, "provider-header-multi.part"), null, default);
        check(multiHeaderSummary?.ProviderSlot == "primary", "multiple provider headers fall back without rejecting the download");
        DownloadSummary? directSummary = null;
        using (var client = Client((r, _) => Ready(Payload(r, small)), new() { Summary = value => directSummary = value }))
            await client.DownloadContent(first, first.Files[0], Path.Combine(root, "direct-summary.part"), null, default);
        check(directSummary?.ProviderSlot == "direct" && directSummary.ProviderHost == "", "source-origin 200 resets provider slot to direct");
        var gatewayCalls = 0; var cloudCalls = 0;
        using (var client = new LauncherBundleDownloader(Root, new Handler((r, _) => {
            gatewayCalls++; check(Gateway(r) && r.Headers.Contains("X-DNF90-Refresh-Link"), "resume first hop forces link refresh on gateway only"); return Ready(Redirect());
        }), options: new() { ForceInitialRefresh = true, UseSystemProxyForCloud = true }, cloudHandler: new Handler((r, _) => {
            cloudCalls++; check(!Gateway(r) && !r.Headers.Contains("X-DNF90-Refresh-Link"), "cloud handler remains isolated from gateway headers"); return Ready(Payload(r, small));
        }))) {
            await client.DownloadContent(first, first.Files[0], Path.Combine(root, "handlers.part"), null, default);
            check(gatewayCalls == 1 && cloudCalls == 1, "separate gateway/cloud clients selected by hop");
        }
        var huge = Data(9 * Block, 9); var release = Release(huge); var generation = 0;
        var active = new int[4]; var peaks = new int[4]; var delays = new List<TimeSpan>(); var throttledSession = new DownloadSession();
        using (var client = Client(async (r, ct) => {
            if (Gateway(r)) return Redirect(generation: ++generation);
            var gen = generation; var index = r.Headers.Range!.Ranges.Single().From!.Value / Block;
            var count = Interlocked.Increment(ref active[gen]);
            lock (peaks) peaks[gen] = Math.Max(peaks[gen], count);
            try {
                await Task.Delay(25, ct);
                if (gen < 3 && index >= gen) { var response = new HttpResponseMessage(gen == 1 ? HttpStatusCode.TooManyRequests : HttpStatusCode.ServiceUnavailable); response.Headers.RetryAfter = new(TimeSpan.FromSeconds(3)); return response; }
                return Payload(r, huge);
            } finally { Interlocked.Decrement(ref active[gen]); }
        }, timing: new() { Delay = (delay, _) => { delays.Add(delay); return Task.CompletedTask; } }, session: throttledSession)) {
            var path = Path.Combine(root, "throttled.part"); await client.DownloadContent(release, release.Files[0], path, null, default);
            check(generation == 3 && peaks[1] == 4 && peaks[2] == 2 && peaks[3] == 1 && delays.All(d => d >= TimeSpan.FromSeconds(3)), "429/503 reduce actual concurrency 4 to 2 to 1 and honor Retry-After");
            check(throttledSession.Select("primary", release.Files[0].Sha256, release.Files[0].Length) == "primary", "CDN 503 honors Retry-After without blacklisting the provider side");
        }
    }
    private static async Task Queue(string root, Action<bool, string> check)
    {
        var small = Data(1024); var large = Data(8 * 1024 * 1024, 10);
        var a = Release(small).Files[0]; var b = Release(large, "Script.pvf").Files[0]; var c = a with { Path = "DpsMeter.dll" };
        var release = Release(small) with { Files = [a, b, c] };
        var destination = Path.Combine(root, "installed"); Directory.CreateDirectory(destination);
        var cache = Path.Combine(root, "queue-cache"); var order = new List<string>();
        using (var delivery = Client((r, _) => {
            if (Gateway(r)) { var hash = r.RequestUri!.AbsolutePath.Split('/').Last(); order.Add(hash); return Ready(Redirect(generation: hash == a.Sha256 ? 1 : 2)); }
            return Ready(Payload(r, r.RequestUri!.AbsolutePath.EndsWith("1") ? small : large));
        }))
        using (var client = ContentUpdater.Client(release))
        using (var transaction = new FileTransaction(destination)) {
            await ContentUpdater.PrepareAll(client, release, release.Files, cache, transaction.Stage, _ => { }, default, delivery);
            transaction.Commit(release.Files.Select(f => f.Path).ToArray(), "fixture"u8.ToArray());
            foreach (var item in release.Files) check(await SafeFiles.Matches(Path.Combine(destination, item.Path), item.Length, item.Sha256), "queue preserves original transaction index for " + item.Path);
        }
        check(order.SequenceEqual(new[] { b.Sha256, a.Sha256 }), "large/small phases are disjoint and duplicate blob shares verified cache");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); var closed = false;
        var plan = new[] { a, c with { Sha256 = new('c', 64) } };
        var error = await Fails(() => ContentTransferQueue.Run(plan, async (index, _, report, token) => {
            if (index == 0) { await entered.Task; throw new InvalidDataException("fixture"); }
            try { entered.TrySetResult(); await Task.Delay(Timeout.Infinite, token); }
            finally { closed = true; }
        }, () => "", _ => { }, default));
        check(error is InvalidDataException && closed, "queue failure cancels and joins every in-flight task before returning");
        var running = 0; var peak = 0; var bigActive = false; var overlap = false; var concurrentCallbacks = 0;
        var many = Enumerable.Range(0, 6).Select(i => a with { Path = "fixture-" + i + ".NPK", Sha256 = i.ToString("x64") }).Prepend(b).ToArray();
        await ContentTransferQueue.Run(many, async (_, item, report, token) => {
            var big = item.Length >= ChunkMap.Threshold;
            if (big) bigActive = true; else if (bigActive) overlap = true;
            var number = Interlocked.Increment(ref running); int old;
            do { old = peak; } while (number > old && Interlocked.CompareExchange(ref peak, number, old) != old);
            try { await Task.Delay(30, token); report(item.Length); }
            finally { Interlocked.Decrement(ref running); if (big) bigActive = false; }
        }, () => "天翼直链", _ => { check(Interlocked.Increment(ref concurrentCallbacks) == 1, "one serialized aggregate progress outlet"); Interlocked.Decrement(ref concurrentCallbacks); }, default);
        check(peak == 3 && !overlap && running == 0, "small queue has three slots and never overlaps large-file phase");
    }
}
