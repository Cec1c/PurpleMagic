using System.Net;
using System.Net.Http.Json;
using System.Net.Security;
using System.Security.Cryptography;
using System.Text.Json;

namespace ServerS5A3;

public sealed record NativeRegistrationRequest(string account, string password);

public static class NativeRegistration
{
    public static async Task Register(PlayerProfile profile, string account, string password)
    {
        profile.ValidateClientProfile();
        ClientProfileSpec.ValidateNativeCredentials(account, password, registration: true);
        if (!profile.ClientSpec.IsS5A9 || string.IsNullOrEmpty(profile.RegistrationUrl))
            throw new InvalidOperationException("此服务器未开启独立注册，请按服务器说明登录建号。");
        using var http = new HttpClient(new HttpClientHandler {
            UseProxy = false, AllowAutoRedirect = false,
            ServerCertificateCustomValidationCallback = (_, cert, _, errors) => cert is not null &&
                (string.IsNullOrEmpty(profile.RegistrationCertificateSha256) ? errors == SslPolicyErrors.None :
                    (errors & SslPolicyErrors.RemoteCertificateNameMismatch) == 0 &&
                    DateTime.UtcNow >= cert.NotBefore.ToUniversalTime() && DateTime.UtcNow <= cert.NotAfter.ToUniversalTime() &&
                    Convert.ToHexString(SHA256.HashData(cert.RawData)).Equals(profile.RegistrationCertificateSha256, StringComparison.OrdinalIgnoreCase))
        }) { Timeout = TimeSpan.FromSeconds(20) };
        using var request = new HttpRequestMessage(HttpMethod.Post, profile.RegistrationUrl) {
            Content = JsonContent.Create(new NativeRegistrationRequest(account.ToLowerInvariant(), password), CoreJson.Default.NativeRegistrationRequest)
        };
        await request.Content.LoadIntoBufferAsync();
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        // Do not reflect server response text into logs/UI: it may echo credentials.
        if (response.StatusCode != HttpStatusCode.Created) throw new InvalidOperationException(response.StatusCode switch {
            HttpStatusCode.Conflict => "账号已存在，请直接登录。",
            HttpStatusCode.BadRequest => "注册资料无效，请检查账号和密码格式。",
            HttpStatusCode.TooManyRequests => "注册请求过于频繁，请稍后重试。",
            _ => "注册服务暂不可用，请稍后重试。"
        });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var body = await response.Content.ReadAsStreamAsync(timeout.Token);
        var bytes = new byte[8193]; var size = 0;
        while (size < bytes.Length) {
            var n = await body.ReadAsync(bytes.AsMemory(size), timeout.Token); if (n == 0) break; size += n;
        }
        if (size > 8192) throw new InvalidDataException("注册响应无效。");
        try {
            using var json = JsonDocument.Parse(bytes.AsMemory(0, size));
            if (json.RootElement.ValueKind != JsonValueKind.Object || !json.RootElement.TryGetProperty("ok", out var ok) || ok.ValueKind != JsonValueKind.True)
                throw new InvalidDataException("注册响应无效。");
        } catch (JsonException) { throw new InvalidDataException("注册响应无效。"); }
    }
}
