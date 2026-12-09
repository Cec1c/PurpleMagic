using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace ServerS5A3;

// Only these named profiles can select executable, configuration and protocol paths.
public sealed class ClientProfileSpec
{
    public string Id { get; }
    public string ExecutableName => IsS5A9 ? "ARAD.exe" : "DNF.exe";
    public string ProcessName => IsS5A9 ? "ARAD" : "DNF";
    public string ConfigSubdirectory => IsS5A9 ? "DNF95" : "DNF";
    public int DirectoryRowStride => IsS5A9 ? 64 : 48;
    public bool IsS5A9 => Id == "s5a9";
    private ClientProfileSpec(string id) => Id = id;
    private static readonly ClientProfileSpec S5A3 = new("s5a3"), S5A9 = new("s5a9");
    public static ClientProfileSpec Resolve(string? value) => value switch
    {
        null or "" or "s5a3" => S5A3,
        "s5a9" => S5A9,
        _ => throw new InvalidDataException("ServerProfile 必须为 s5a3 或 s5a9。")
    };

    public bool AllowsContent(string path)
    {
        var p = path.ToLowerInvariant();
        if (p == ExecutableName.ToLowerInvariant() || p is "script.pvf" or "dstr.dat") return true;
        if (p.StartsWith("imagepacks2/", StringComparison.Ordinal) && p.EndsWith(".npk", StringComparison.Ordinal)) return true;
        if (!IsS5A9) return p is "combatpower.dll" or "dpsmeter.dll";
        return p is "aradbase.dll" or "d95native.dll" or "95jp.dll" or "dpsmeter.ini" ||
            p.StartsWith("soundpacks/", StringComparison.Ordinal) && p.EndsWith(".npk", StringComparison.Ordinal) ||
            p.StartsWith("dps/", StringComparison.Ordinal) && p.EndsWith(".png", StringComparison.Ordinal);
    }

    public static void ValidateNativeCredentials(string account, string password, bool registration = false)
    {
        if (!Regex.IsMatch(account, @"^[A-Za-z0-9_-]{1,30}\z") || password.Length < (registration ? 6 : 1) || password.Length > 64)
            throw new InvalidDataException(registration ? "账号须为 1–30 位字母、数字、下划线或短横线，密码须为 6–64 位。" : "账号或密码格式无效。");
    }

    public static string NativeArguments(string account, string password, string host, int port)
    {
        ValidateNativeCredentials(account, password);
        if (!IPAddress.TryParse(host, out var ip) || ip.AddressFamily != AddressFamily.InterNetwork || port is < 1024 or > 65535)
            throw new InvalidDataException("游戏入口无效。");
        var digest = Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(password))).ToLowerInvariant();
        return $"99?{host}?{port}?{account.ToLowerInvariant()}?{digest}?1?0?0?0?0?0?2?0?0?0?0";
    }

    public void VerifyIsolation(string directory)
    {
        if (!IsS5A9) return;
        var path = Path.Combine(directory, "D95Native.dll");
        if (!File.Exists(path) || new FileInfo(path).Length is < 1 or > 16 * 1024 * 1024 || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("缺少有效的 D95Native.dll，请检查更新以安装 DNF95 隔离组件。");
        var bytes = File.ReadAllBytes(path);
        bool Has(string marker) => bytes.AsSpan().IndexOf(Encoding.ASCII.GetBytes(marker)) >= 0 ||
            bytes.AsSpan().IndexOf(Encoding.Unicode.GetBytes(marker)) >= 0;
        if (!Has(@"Low\DNF95\") || !Has("D95 isolation:"))
            throw new InvalidDataException("D95Native.dll 未包含 DNF95 隔离标记，请检查更新。");
    }
}
