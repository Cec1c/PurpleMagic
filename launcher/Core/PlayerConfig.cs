using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ServerS5A3;

public sealed record PlayerProfile(string ApiUrl, string CertificateSha256, string UpdatePublicKey,
    string SettingsUrl, string GameHost, int BootstrapPort, string ExeSha256, string PvfSha256, string DefaultClientDirectory)
{
    public string ServerProfile { get; init; } = "s5a3";
    public string RegistrationUrl { get; init; } = "";
    public string RegistrationCertificateSha256 { get; init; } = "";
    [System.Text.Json.Serialization.JsonIgnore]
    public ClientProfileSpec ClientSpec => ClientProfileSpec.Resolve(ServerProfile);
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsLocalDirect => ClientSpec.IsS5A9 && string.IsNullOrEmpty(ApiUrl);
    public void ValidateClientProfile()
    {
        var spec = ClientSpec;
        if (string.IsNullOrEmpty(ApiUrl) && (!IsLocalDirect || GameHost != "127.0.0.1" || !string.IsNullOrEmpty(RegistrationUrl)))
            throw new InvalidDataException("仅 s5a9 本机直连模式可省略更新入口，游戏地址须为 127.0.0.1 且不配置注册入口。");
        if (spec.IsS5A9 && (ChannelHistory is not null || AntiCheat is { Enabled: true } || EnableQQBinding || RequireQQBinding))
            throw new InvalidDataException("s5a9 不支持此账号或客户端兼容策略。");
        if (!string.IsNullOrEmpty(RegistrationUrl))
        {
            if (!spec.IsS5A9 || !Uri.TryCreate(RegistrationUrl, UriKind.Absolute, out var url) || url.Scheme != "https" ||
                url.UserInfo != "" || url.Query != "" || url.Fragment != "" || url.AbsolutePath != "/api/register")
                throw new InvalidDataException("注册入口必须为 HTTPS /api/register。");
        }
        if (!string.IsNullOrEmpty(RegistrationCertificateSha256) &&
            (string.IsNullOrEmpty(RegistrationUrl) || !Regex.IsMatch(RegistrationCertificateSha256, "^[a-fA-F0-9]{64}$")))
            throw new InvalidDataException("注册证书指纹无效。");
    }
    private readonly string[] allowedCloudDownloadHosts = [];
    public string[] AllowedCloudDownloadHosts { get => allowedCloudDownloadHosts; init => allowedCloudDownloadHosts = value ?? []; }
    public void ValidateCloudDownloadHosts() => CloudHostPolicy.Validate(AllowedCloudDownloadHosts);
    public string[] EffectiveCloudDownloadHosts(PlayerProfile? published = null) =>
        CloudHostPolicy.Validate(AllowedCloudDownloadHosts).Union(CloudHostPolicy.Validate(published?.AllowedCloudDownloadHosts), StringComparer.Ordinal).ToArray();
    private readonly string downloadTransportPolicy = "";
    public string DownloadTransportPolicy { get => downloadTransportPolicy; init => downloadTransportPolicy = value ?? ""; }
    public void ValidateDownloadTransportPolicy()
    {
        if (DownloadTransportPolicy is not ("" or "direct-or-cloud" or "cloud-only"))
            throw new InvalidDataException("下载传输策略无效。");
    }
    public bool RequiresCloudRedirect(PlayerProfile? published = null)
    {
        ValidateDownloadTransportPolicy(); published?.ValidateDownloadTransportPolicy();
        return DownloadTransportPolicy == "cloud-only" || published?.DownloadTransportPolicy == "cloud-only";
    }
    public ChannelHistoryCompatibility? ChannelHistory { get; init; }
    public string MinimumLauncherVersion { get; init; } = "";
    public bool EnableQQBinding { get; init; } = false;
    public bool RequireQQBinding { get; init; } = false;
    public AntiCheatPolicy? AntiCheat { get; init; }
    public int ChannelServerId { get; init; }
    // Explicit temporary compatibility during a staged server migration.
    public int? PreviousChannelServerId { get; init; }
}

public sealed class PlayerPreferences
{
    public string ClientDirectory { get; set; } = "";
    public string Account { get; set; } = "";
    public string SecondaryAccount { get; set; } = "";
    public bool RememberAccount { get; set; } = true;
    public bool CheckUpdates { get; set; } = true;
    public static PlayerPreferences Load(string path)
    {
        try { return JsonSerializer.Deserialize(File.ReadAllText(path), CoreJson.Default.PlayerPreferences) ?? new(); }
        catch (Exception e) when (e is IOException or JsonException) { return new(); }
    }
    public void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(this, CoreJson.Default.PlayerPreferences));
        File.Move(path + ".tmp", path, true);
    }
}

public static class GameContract
{
    public static string FindClientDirectory(string launcherDirectory, string configured, string serverProfile = "s5a3")
    {
        foreach (var candidate in new[] { configured, launcherDirectory, Path.Combine(launcherDirectory, "client") })
            if (!string.IsNullOrWhiteSpace(candidate) && File.Exists(Path.Combine(candidate, ClientProfileSpec.Resolve(serverProfile).ExecutableName)) && File.Exists(Path.Combine(candidate, "Script.pvf")))
                return Path.GetFullPath(candidate);
        return "";
    }

    public static string Arguments(string token, string host, int port)
    {
        if (!Regex.IsMatch(token, "^de509f65[a-f0-9]{24}$") || !System.Net.IPAddress.TryParse(host, out _) || port is < 1024 or > 65535)
            throw new InvalidDataException("登录凭据或游戏入口无效。");
        return $"99?{host}?{port}?0?{token}?01?1?0?0?0?0?1?9n2b1c8r3w7y?0?0?19847";
    }
    public static async Task VerifyClient(string directory, PlayerProfile profile)
    {
        profile.ValidateClientProfile();
        profile.ClientSpec.VerifyIsolation(directory);
        foreach (var (file, expected) in new[] { (profile.ClientSpec.ExecutableName, profile.ExeSha256), ("Script.pvf", profile.PvfSha256) })
        {
            var path = Path.Combine(directory, file);
            if (!File.Exists(path))
                throw new InvalidDataException($"缺少核心文件 {file}，可能是客户端路径选择错误，请点击「更改」选择包含完整游戏资源的正确客户端目录或重新检查更新。");
            await using var stream = File.OpenRead(path);
            if (stream.Length == 0)
                throw new InvalidDataException($"核心文件 {file} 为 0 字节，文件未下载完成或已损坏，请重新检查更新；若安全软件有隔离记录，请核对官方文件来源。");
            if (profile.IsLocalDirect && string.IsNullOrEmpty(expected)) continue;
            var actual = Convert.ToHexString(await SHA256.HashDataAsync(stream));
            if (!actual.Equals(expected, StringComparison.OrdinalIgnoreCase) &&
                !(file == "DNF.exe" && !profile.ClientSpec.IsS5A9 && NativeGuildCompatibility.AcceptsDerivative(profile, actual)))
                throw new InvalidDataException($"{file} 与测试服版本不一致，请选择匹配的客户端目录。");
        }
    }
}

public static class LaunchErrors
{
    public static string Win32(int code) => $"启动失败（Win32 {code}）：" + (code switch {
        225 => "Windows 安全软件阻止了此文件。请查看保护历史记录，核对官方来源后重新检查更新。",
        226 => "文件已被 Windows 安全软件移除。请查看隔离记录并从官方来源重新下载。",
        5 => "没有访问权限。请检查客户端目录权限、文件只读属性及安全软件的拦截记录。",
        740 => "此程序要求管理员权限。请检查游戏程序的兼容性设置，并按发行说明使用管理员权限启动。",
        193 => "可执行文件格式无效或系统架构不兼容。请重新下载完整客户端，并确认 Windows 版本符合要求。",
        32 or 33 => "文件正被其他程序占用。请等待更新或安全软件扫描结束后重试。",
        112 => "磁盘空间不足。请为客户端和登录器当前目录所在磁盘释放空间后重试。",
        _ => "请核对客户端路径和核心文件，点击「更改」选择完整客户端目录后重新检查更新。"
    });
    public static string EarlyExit(uint code) => $"游戏启动后提前退出（错误码 0x{code:X8}）：" + ExitAdvice(code);
    public static string RuntimeExit(uint code, TimeSpan uptime)
    {
        var minutes = Math.Max(1, (int)Math.Round(uptime.TotalMinutes));
        return $"游戏运行约 {minutes} 分钟后异常退出（错误码 0x{code:X8}）：" + ExitAdvice(code);
    }
    internal static string ExitAdvice(uint code) => (code switch {
        0xC0000135 => "缺少运行所需的 DLL。请安装发行说明中的运行库，并检查更新和隔离记录。",
        0xC000007B => "程序或 DLL 的格式、位数不匹配。请重新检查更新并安装匹配的运行库，勿混用其他客户端的 DLL。",
        0xC0000005 => "发生内存访问违规。请导出本次诊断包，检查客户端完整性及第三方插件兼容性。",
        0xC0000142 => "DLL 初始化失败。请检查运行库和安全软件记录，重启 Windows 后重试。",
        _ => "请检查客户端完整性，并将本次诊断包交给管理员排查。"
    });
}
