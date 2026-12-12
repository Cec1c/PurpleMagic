using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using ServerS5A3;

namespace Dnf90.Launcher;

internal static class CloudHttpFactory
{
    internal static SocketsHttpHandler Gateway(PlayerProfile root)
    {
        var handler = Base(false);
        handler.SslOptions.RemoteCertificateValidationCallback = (_, certificate, _, errors) =>
            GatewayCertificateAllowed(root, certificate, errors);
        return handler;
    }
    internal static bool GatewayCertificateAllowed(PlayerProfile root, X509Certificate? certificate, SslPolicyErrors errors)
    {
        if (root.CertificateSha256 == "") return errors == SslPolicyErrors.None;
        if (certificate is null) return false;
        using var leaf = new X509Certificate2(certificate);
        return PlayerApi.CertificateAllowed(new Uri(root.ApiUrl), leaf, errors, root);
    }
    internal static SocketsHttpHandler Cloud(bool useSystemProxy)
    {
        var handler = Base(useSystemProxy);
        if (useSystemProxy) handler.Proxy = HttpClient.DefaultProxy;
        // context.DnsEndPoint is the proxy endpoint when a proxy is in use.
        handler.ConnectCallback = (context, token) => Connect(context.DnsEndPoint, token);
        return handler;
    }
    private static SocketsHttpHandler Base(bool proxy) => new()
    {
        AllowAutoRedirect = false, UseCookies = false, UseProxy = proxy,
        Credentials = null, DefaultProxyCredentials = null, AutomaticDecompression = DecompressionMethods.None,
        ConnectTimeout = TimeSpan.FromSeconds(15), PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    };
    internal static async ValueTask<Stream> Connect(DnsEndPoint endpoint, CancellationToken token)
    {
        var addresses = await Dns.GetHostAddressesAsync(endpoint.Host, token);
        foreach (var address in addresses.OrderBy(a => a.AddressFamily == AddressFamily.InterNetwork ? 0 : 1)) {
            token.ThrowIfCancellationRequested();
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            try {
                await socket.ConnectAsync(new IPEndPoint(address, endpoint.Port), timeout.Token);
                return new NetworkStream(socket, ownsSocket: true);
            } catch (Exception error) when (error is SocketException or OperationCanceledException) {
                socket.Dispose(); token.ThrowIfCancellationRequested();
            }
        }
        throw new IOException("云盘连接失败，可关闭系统代理后重试。");
    }
}
