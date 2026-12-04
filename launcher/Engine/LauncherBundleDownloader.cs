using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using ServerS5A3;

namespace Dnf90.Launcher;

/// <summary>Transport for already verified launcher bundles and immutable game blobs; never account requests.</summary>
public sealed class LauncherBundleDownloader : IDisposable
{
    public const string CapabilityHeader = "X-DNF90-Bundle-Transport";
    public const string Capability = "baidu-v1";
    public const string CloudCapabilityHeader = "X-DNF90-Cloud-Transport";
    public const string CloudCapability = "tianyi-v2";
    private const int MaxRedirects = 4;
    private readonly Uri origin;
    private readonly HttpClient http;
    private readonly TimeSpan idleTimeout;
    private readonly bool cloudOnly;
    private readonly string[] extraCloudHosts;
    private readonly DownloadTiming timing;
    private sealed class SlowStreamException : IOException { }
    private sealed class DownloadUnavailableException(string message) : IOException(message) { }
    private sealed class TransferFailure(bool provider, TimeSpan? retryAfter = null, bool slow = false) : IOException
    {
        internal bool Provider { get; } = provider;
        internal TimeSpan? RetryAfter { get; } = retryAfter;
        internal bool Slow { get; } = slow;
    }

    public LauncherBundleDownloader(PlayerProfile root, bool cloudOnly = false, string[]? extraCloudHosts = null) : this(root, CreateHandler(root), cloudOnly: cloudOnly, extraCloudHosts: extraCloudHosts) { }

    // Tests own an isolated handler; production never reuses an account HttpClient or its headers.
    internal LauncherBundleDownloader(PlayerProfile root, HttpMessageHandler handler, TimeSpan? idleTimeout = null, bool cloudOnly = false, DownloadTiming? timing = null, string[]? extraCloudHosts = null)
    {
        SignedUpdate.RequireHttps(root.ApiUrl);
        this.cloudOnly = root.RequiresCloudRedirect() || cloudOnly;
        // Each source has its own 32-entry bound; the verified union may contain 64.
        this.extraCloudHosts = root.EffectiveCloudDownloadHosts();
        if (extraCloudHosts is not null) {
            if (extraCloudHosts.Length > 64) throw new InvalidDataException("云下载主机列表过长。");
            this.extraCloudHosts = this.extraCloudHosts.Union(extraCloudHosts.SelectMany(p => CloudHostPolicy.Validate([p])), StringComparer.Ordinal).ToArray();
        }
        this.timing = timing ?? new();
        origin = new Uri(root.ApiUrl);
        http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        this.idleTimeout = idleTimeout ?? TimeSpan.FromSeconds(20);
    }

    internal static HttpClientHandler CreateHandler(PlayerProfile root) => new()
    {
        AllowAutoRedirect = false, UseCookies = false, UseProxy = false,
        UseDefaultCredentials = false, Credentials = null,
        AutomaticDecompression = DecompressionMethods.None,
        ServerCertificateCustomValidationCallback = (request, cert, _, errors) =>
            request.RequestUri is { } uri && (root.CertificateSha256 == "" ? errors == System.Net.Security.SslPolicyErrors.None : PlayerApi.CertificateAllowed(uri, cert, errors, root))
    };

    /// <summary>Returns a verified immutable cache file; caller still performs installer/signature checks.</summary>
    public async Task<string> Download(BundleRelease release, string cacheDirectory, Action<long>? progress, CancellationToken cancel)
    {
        var url = ValidateRelease(release);
        var cache = Path.GetFullPath(cacheDirectory);
        SafeFiles.NoLinks(cache); Directory.CreateDirectory(cache);
        var key = release.Sha256[..16].ToLowerInvariant() + "-" + release.Size.ToString(CultureInfo.InvariantCulture);
        var complete = Path.Combine(cache, key + ".zip");
        var partial = Path.Combine(cache, key + ".part");
        var lockPath = Path.Combine(cache, key + ".lock");
        SafeFiles.NoLinks(lockPath); SafeFiles.NoLinks(complete); SafeFiles.NoLinks(partial);
        // Leave the lock file in place: deleting it after close permits two different lock handles.
        using var exclusive = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        deadline.CancelAfter(TimeSpan.FromMinutes(30));
        var token = deadline.Token;
        try
        {
            token.ThrowIfCancellationRequested();
            if (await SafeFiles.Matches(complete, release.Size, release.Sha256, token))
            { progress?.Invoke(release.Size); return complete; }
            File.Delete(complete);
            if (await SafeFiles.Matches(partial, release.Size, release.Sha256, token))
            { File.Move(partial, complete); progress?.Invoke(release.Size); return complete; }
            if (File.Exists(partial) && new FileInfo(partial).Length >= release.Size) File.Delete(partial);

            await TransferWithRetry(url, release.Size, partial, progress, token);
            if (!await SafeFiles.Matches(partial, release.Size, release.Sha256, token))
                throw new InvalidDataException("登录器更新摘要不匹配。");
            SafeFiles.NoLinks(complete); File.Move(partial, complete, true);
            return complete;
        }
        catch (InvalidDataException)
        {
            // Integrity/policy failures are terminal, not a reason to accept an alternative payload.
            SafeFiles.NoLinks(partial); File.Delete(partial);
            throw new InvalidDataException("登录器更新响应未通过校验，已丢弃临时文件。");
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        { throw new OperationCanceledException("登录器下载已取消，可继续下载。", cancel); }
        catch (OperationCanceledException)
        { throw new IOException("登录器下载超时，可继续下载。"); }
        // Do not expose signed CDN query strings through HTTP exception messages or inner exceptions.
        catch (DownloadUnavailableException) { throw; }
        catch (HttpRequestException) { throw new IOException("登录器下载连接失败，可继续下载。"); }
        catch (IOException) { throw new IOException("登录器下载未完成，可继续下载。"); }
    }

    // Uses the existing content partial-file name, so a 0.2.8 download can resume
    // through Baidu after upgrading. Only the signed blob identity is accepted.
    public async Task DownloadContent(ContentRelease release, ContentFile file, string partial, Action<long>? progress, CancellationToken cancel)
    {
        var size = ContentUpdater.TransferSize(file);
        var hash = file.Compression == "gzip" ? file.BlobSha256 : file.Sha256;
        SignedUpdate.RequireHttps(release.Endpoint);
        var source = new Uri(release.Endpoint);
        if (source.Host != origin.Host || source.Port != origin.Port || source.AbsolutePath != "/" || source.Query != "" || source.Fragment != "" ||
            !Trust.Hash(hash) || size < 1 || size > 8L * 1024 * 1024 * 1024 || !file.Downloadable ||
            !release.Files.Contains(file) || file.Compression is not ("" or "none" or "gzip"))
            throw new InvalidDataException("资源下载身份无效。");
        var entry = new Uri(source, "/blobs/" + hash.ToLowerInvariant());
        SafeFiles.NoLinks(partial); Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(partial))!);
        SafeFiles.NoLinks(partial + ".lock");
        using var exclusive = new FileStream(partial + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        try
        {
            cancel.ThrowIfCancellationRequested();
            if (await SafeFiles.Matches(partial, size, hash, cancel)) { progress?.Invoke(size); return; }
            await TransferWithRetry(entry, size, partial, progress, cancel);
            if (!await SafeFiles.Matches(partial, size, hash, cancel)) throw new InvalidDataException("资源摘要不匹配。");
        }
        catch (InvalidDataException) { SafeFiles.NoLinks(partial); File.Delete(partial); throw new InvalidDataException("资源下载未通过校验，已丢弃临时文件。"); }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested) { throw Unavailable(false); }
        catch (DownloadUnavailableException) { throw; }
        catch (HttpRequestException) { throw new IOException("资源下载连接失败，可继续下载。"); }
        catch (IOException) { throw new IOException("资源下载中断，可继续下载。"); }
    }

    private Uri ValidateRelease(BundleRelease release)
    {
        if (!Trust.Hash(release.Sha256) || release.Size is < 1 or > SignedUpdate.MaxPackageBytes || !Version.TryParse(release.Version, out _))
            throw new InvalidDataException("登录器包信息无效。");
        SignedUpdate.RequireHttps(release.Url);
        var uri = new Uri(release.Url);
        if (uri.Host != origin.Host || uri.Port != origin.Port || uri.Query != "" || uri.Fragment != "" ||
            uri.AbsolutePath != LauncherBuild.ChannelPath + "bundles/" + release.Sha256.ToLowerInvariant() + ".zip")
            throw new InvalidDataException("登录器包必须使用受信网关的内容寻址地址。");
        return uri;
    }

    private void RequireProvider(Uri uri)
    {
        if (!uri.IsAbsoluteUri) throw new InvalidDataException("登录器下载跳转地址不允许。");
        var host = uri.IdnHost;
        var raw = uri.OriginalString;
        var authorityStart = raw.IndexOf("://", StringComparison.Ordinal) + 3;
        var authorityEnd = raw.IndexOfAny(['/', '?', '#'], authorityStart);
        var authority = raw[authorityStart..(authorityEnd < 0 ? raw.Length : authorityEnd)];
        if (uri.Scheme != "https" || uri.Port != 443 || uri.UserInfo != "" || uri.Fragment != "" ||
            raw.Any(c => c <= 32) || raw.Contains('#') || uri.Host.Any(c => c > 127) ||
            !(authority.Equals(host, StringComparison.OrdinalIgnoreCase) || authority.Equals(host + ":443", StringComparison.OrdinalIgnoreCase)) ||
            host == origin.IdnHost || !CloudHostPolicy.IsAllowed(host, extraCloudHosts))
            throw new InvalidDataException("登录器下载跳转地址不允许。");
    }

    private static long PartialLength(string partial) => File.Exists(partial) ? new FileInfo(partial).Length : 0;
    private static DownloadUnavailableException Unavailable(bool provider) => new(provider
        ? "云盘直链极慢或反复断流，已保留下载进度。请检查网络或打开 Launcher Doctor 体检后重试。"
        : "无法获取下载直链，云端繁忙或网络不可用。请稍后重试或打开 Launcher Doctor 体检。");

    private async Task TransferWithRetry(Uri entry, long size, string partial, Action<long>? progress, CancellationToken cancel)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        deadline.CancelAfter(timing.Budget);
        var started = Stopwatch.GetTimestamp(); var failures = 0; var slowSwitches = 0; var fresh = false;
        for (var attempt = 0; attempt < 20; attempt++) {
            deadline.Token.ThrowIfCancellationRequested();
            var offset = PartialLength(partial);
            try { await Transfer(entry, size, partial, progress, deadline.Token, fresh); return; }
            catch (TransferFailure failure) {
                cancel.ThrowIfCancellationRequested();
                var advanced = PartialLength(partial) - offset;
                failures = advanced >= 256 * 1024 ? 0 : failures + 1;
                if (failure.Slow) slowSwitches++;
                if (failures >= 6 || slowSwitches >= 6 || attempt == 19) throw Unavailable(failure.Provider);
                fresh = failure.Provider;
                var pause = DownloadTiming.RetryDelay(failure.RetryAfter, failures, Random.Shared.NextDouble());
                var remaining = timing.Budget - Stopwatch.GetElapsedTime(started);
                if (pause > TimeSpan.FromSeconds(120) || pause >= remaining) throw Unavailable(failure.Provider);
                await timing.Delay(pause, deadline.Token);
            }
        }
    }

    private async Task Transfer(Uri entry, long size, string partial, Action<long>? progress, CancellationToken cancel, bool fresh)
    {
        SafeFiles.NoLinks(partial);
        long offset = PartialLength(partial);
        if (offset >= size) { File.Delete(partial); offset = 0; }
        var current = entry; var reachedProvider = false;
        var visited = new HashSet<string>(StringComparer.Ordinal);
        try {
            for (var hop = 0; ; hop++) {
                if (!visited.Add(current.AbsoluteUri)) throw new InvalidDataException("登录器下载跳转循环。");
                using var request = new HttpRequestMessage(HttpMethod.Get, current);
                request.Headers.AcceptEncoding.Add(new StringWithQualityHeaderValue("identity"));
                if (offset > 0) request.Headers.Range = new RangeHeaderValue(offset, null);
                if (hop == 0) {
                    request.Headers.Add(CapabilityHeader, Capability);
                    request.Headers.Add(CloudCapabilityHeader, CloudCapability);
                    if (fresh) request.Headers.Add("X-DNF90-Refresh-Link", "1");
                }
                if (hop != 0) request.Headers.UserAgent.ParseAdd(CloudHostPolicy.IsBaiduHost(current.IdnHost) ? "pan.baidu.com" : "PurpleMagic");
                using var response = await Send(request, cancel);
                if (response.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Redirect or HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect) {
                    if (hop >= MaxRedirects || response.Headers.Location is not { } location || !Uri.TryCreate(current, location, out var next))
                        throw new InvalidDataException("登录器下载跳转无效或超过限制。");
                    RequireProvider(next); current = next; reachedProvider = true; continue;
                }
                if (cloudOnly && hop == 0 && response.StatusCode is HttpStatusCode.OK or HttpStatusCode.PartialContent)
                    throw new TransferFailure(false); // Headers only: never open the response stream or .part.
                if (response.StatusCode == HttpStatusCode.PartialContent) {
                    var range = response.Content.Headers.ContentRange;
                    if (range is null || range.Unit != "bytes" || range.From != offset || range.To != size - 1 || range.Length != size)
                        throw new InvalidDataException("登录器下载断点范围不匹配。");
                } else if (response.StatusCode == HttpStatusCode.OK) {
                    offset = 0;
                    if (response.Content.Headers.ContentRange is not null) throw new InvalidDataException("完整响应包含断点范围。");
                } else throw new TransferFailure(reachedProvider, DownloadTiming.RetryAfter(response.Headers.RetryAfter, DateTimeOffset.UtcNow));
                if (response.Content.Headers.ContentEncoding.Any(e => !e.Equals("identity", StringComparison.OrdinalIgnoreCase)) ||
                    response.Content.Headers.ContentLength is { } length && length != size - offset)
                    throw new InvalidDataException("登录器下载编码或长度不匹配。");
                await Save(response.Content, partial, offset, size, progress, cancel);
                return;
            }
        }
        catch (InvalidDataException) { throw; }
        catch (TransferFailure) { throw; }
        catch (SlowStreamException) { throw new TransferFailure(reachedProvider, slow: true); }
        catch (Exception error) when (error is IOException or HttpRequestException) { throw new TransferFailure(reachedProvider); }
    }

    private async Task<HttpResponseMessage> Send(HttpRequestMessage request, CancellationToken cancel)
    {
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        idle.CancelAfter(idleTimeout);
        try { return await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, idle.Token); }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
        { throw new IOException("下载源响应超时，正在重试。"); }
    }

    private async Task Save(HttpContent content, string partial, long offset, long size, Action<long>? progress, CancellationToken cancel)
    {
        SafeFiles.NoLinks(partial);
        await using var input = await content.ReadAsStreamAsync(cancel);
        await using var output = new FileStream(partial, offset == 0 ? FileMode.Create : FileMode.Append, FileAccess.Write, FileShare.None, 65536, true);
        var buffer = new byte[65536]; long transferred = 0;
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        using var stall = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        using var monitorStop = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        using var readToken = CancellationTokenSource.CreateLinkedTokenSource(idle.Token, stall.Token);
        var started = Stopwatch.GetTimestamp(); var window = new DownloadRateWindow(timing); var slow = 0;
        async Task Monitor()
        {
            try {
                while (true) {
                    await Task.Delay(timing.Interval, monitorStop.Token);
                    var bytes = Interlocked.Read(ref transferred);
                    if (window.Observe(Stopwatch.GetElapsedTime(started), bytes, size - offset - bytes)) {
                        Interlocked.Exchange(ref slow, 1); stall.Cancel(); return;
                    }
                }
            } catch (OperationCanceledException) when (monitorStop.IsCancellationRequested) { }
        }
        var monitor = Monitor();
        try {
            while (true) {
                cancel.ThrowIfCancellationRequested();
                idle.CancelAfter(idleTimeout);
                int read;
                try { read = await input.ReadAsync(buffer, readToken.Token); }
                catch (OperationCanceledException) when (!cancel.IsCancellationRequested) {
                    if (Volatile.Read(ref slow) != 0) throw new SlowStreamException();
                    throw new IOException("下载源长时间没有数据，正在重试。");
                }
                idle.CancelAfter(Timeout.InfiniteTimeSpan);
                if (read == 0) break;
                if (read > size - offset - transferred) throw new InvalidDataException("登录器更新负载超过签名大小。");
                await output.WriteAsync(buffer.AsMemory(0, read), cancel);
                var bytes = Interlocked.Add(ref transferred, read); progress?.Invoke(offset + bytes);
            }
            if (offset + transferred != size) throw new IOException("登录器下载中断。");
        } finally {
            monitorStop.Cancel(); await monitor;
            await output.FlushAsync(CancellationToken.None); output.Flush(true);
        }
    }

    public void Dispose() => http.Dispose();
}
