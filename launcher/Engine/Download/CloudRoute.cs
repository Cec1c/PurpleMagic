using System.Net;
using System.Net.Http.Headers;
using ServerS5A3;

namespace Dnf90.Launcher;

internal sealed record CloudResponse(HttpResponseMessage Message, bool Provider) : IDisposable
{ public void Dispose() => Message.Dispose(); }

// A single file coordinator owns URL generation/refresh. Workers only use the resolved generation;
// they never refresh independently. All workers are joined before advancing the generation.
internal sealed class CloudRoute(Uri entry, HttpClient gateway, HttpClient cloud, Action<Uri> requireProvider,
    bool cloudOnly, string preference, TimeSpan idleTimeout, bool forceRefresh)
{
    private Uri? resolved;
    private int generation;
    private bool fresh = forceRefresh;
    internal string Preference { get; set; } = preference;
    internal string Host { get; private set; } = "";
    internal string Channel { get; private set; } = "";
    internal string ProviderSlot { get; private set; } = "direct";
    internal string ActiveSlot => ProviderSlot is "primary" or "backup" ? ProviderSlot :
        Preference is "primary" or "backup" ? Preference : "direct";
    internal int Generation => generation;
    internal void Refresh(int failedGeneration, bool provider)
    {
        if (generation != failedGeneration) return;
        generation++; resolved = null; fresh = provider;
    }
    internal async Task<CloudResponse> Open(long offset, long? end, CancellationToken cancel)
    {
        var current = resolved ?? entry;
        var provider = resolved is not null;
        var visited = new HashSet<string>(StringComparer.Ordinal);
        try {
            for (var hop = provider ? 1 : 0; ; hop++) {
                cancel.ThrowIfCancellationRequested();
                if (!visited.Add(current.AbsoluteUri)) throw new InvalidDataException("下载跳转循环。");
                if (provider) requireProvider(current);
                using var request = new HttpRequestMessage(HttpMethod.Get, current);
                request.Headers.AcceptEncoding.Add(new StringWithQualityHeaderValue("identity"));
                if (offset > 0 || provider && end is not null) request.Headers.Range = new RangeHeaderValue(offset, provider ? end : null);
                if (!provider) {
                    request.Headers.Add(LauncherBundleDownloader.CapabilityHeader, LauncherBundleDownloader.Capability);
                    request.Headers.Add(LauncherBundleDownloader.CloudCapabilityHeader, LauncherBundleDownloader.CloudCapability);
                    request.Headers.Add("X-DNF90-Cloud-Provider", Preference);
                    if (fresh) request.Headers.Add("X-DNF90-Refresh-Link", "1");
                } else request.Headers.UserAgent.ParseAdd(CloudHostPolicy.IsBaiduHost(current.IdnHost) ? "pan.baidu.com" : "PurpleMagic");
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
                timeout.CancelAfter(idleTimeout);
                HttpResponseMessage response;
                try { response = await (provider ? cloud : gateway).SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token); }
                catch (OperationCanceledException) when (!cancel.IsCancellationRequested) { throw new TransferFailure(provider); }
                if (response.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Redirect or HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect) {
                    using (response) {
                        if (hop >= 4 || response.Headers.Location is not { } location || !Uri.TryCreate(current, location, out var next))
                            throw new InvalidDataException("下载跳转无效或超过限制。");
                        requireProvider(next);
                        if (!provider) ProviderSlot = ProviderSlotFrom(response, next);
                        Host = next.IdnHost; Channel = ProviderSlot == "backup" ? "备用线路" : "主线路";
                        current = next; provider = true; continue;
                    }
                }
                if (provider) { resolved = current; Host = current.IdnHost; Channel = ProviderSlot == "backup" ? "备用线路" : "主线路"; }
                if (cloudOnly && !provider && response.StatusCode is HttpStatusCode.OK or HttpStatusCode.PartialContent) {
                    response.Dispose(); throw new TransferFailure(false);
                }
                if (response.StatusCode is not (HttpStatusCode.OK or HttpStatusCode.PartialContent)) {
                    var unavailableSlot = !provider && response.StatusCode == HttpStatusCode.ServiceUnavailable &&
                        (Preference is "primary" or "backup") ? Preference : null;
                    using (response) throw new TransferFailure(provider,
                        DownloadTiming.RetryAfter(response.Headers.RetryAfter, DateTimeOffset.UtcNow),
                        throttled: response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable,
                        unavailableSlot: unavailableSlot is "primary" or "backup" ? unavailableSlot : null);
                }
                if (!provider) { ProviderSlot = "direct"; Host = ""; Channel = "源站直连"; }
                return new(response, provider);
            }
        } catch (InvalidDataException) { throw; }
        catch (TransferFailure) { throw; }
        catch (Exception error) when (error is IOException or HttpRequestException) { throw new TransferFailure(provider); }
    }

    private string ProviderSlotFrom(HttpResponseMessage response, Uri next)
    {
        if (response.Headers.TryGetValues("X-DNF90-Cloud-Provider-Used", out var values))
        {
            var headers = values.ToArray();
            if (headers.Length == 1)
            {
                switch (headers[0].Trim().ToLowerInvariant())
                {
                    case "openlist": return "primary";
                    case "backup-openlist":
                    case "baidu": return "backup";
                }
            }
        }
        return CloudHostPolicy.IsBaiduHost(next.IdnHost) || Preference == "backup" ? "backup" : "primary";
    }
    internal static void Validate(HttpResponseMessage response, long offset, long end, long size)
    {
        if (response.StatusCode == HttpStatusCode.PartialContent) {
            var range = response.Content.Headers.ContentRange;
            if (range is null || range.Unit != "bytes" || range.From != offset || range.To != end || range.Length != size)
                throw new InvalidDataException("下载断点范围不匹配。");
        } else if (response.Content.Headers.ContentRange is not null) throw new InvalidDataException("完整响应包含断点范围。");
        if (response.Content.Headers.ContentEncoding.Any(e => !e.Equals("identity", StringComparison.OrdinalIgnoreCase)) ||
            response.Content.Headers.ContentLength is { } length && length != end - offset + 1)
            throw new InvalidDataException("下载编码或长度不匹配。");
    }
}
