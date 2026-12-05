using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace Dnf90.Launcher;

public sealed record LauncherPaths(string LauncherRoot, string InstallRoot, string DataRoot,
    string StateRoot, string? PortableCacheRoot, bool IsLegacyAppDataInstall)
{
    public const string DataDirectoryName = ".purplemagic";
    public const string BundleMarker = "DNF90-Flutter-bundle-v1";
    public const string LegacyWarning = "当前已是最新版登录器，可直接正常游玩。外层启动文件仍为旧版单文件入口；如需将设置与缓存整理到客户端目录，可按需从官网下载新版 PurpleMagic.exe 替换外层文件（非必须）。";

    public static LauncherPaths ResolveFromAppDirectory(string appDirectory, string flavor = "standard")
    {
        if (flavor is not ("standard" or "anticheat")) throw new InvalidDataException("发行包类型无效。");
        var app = Path.TrimEndingDirectorySeparator(Path.GetFullPath(appDirectory));
        var install = Path.GetFileName(app).Equals("app", StringComparison.OrdinalIgnoreCase) ? Path.GetDirectoryName(app)! : app;
        var root = app;
        string? cache = null;
        var legacy = false;
        var marker = Path.Combine(install, ".portable.json");
        SafeFiles.NoLinks(marker);
        if (File.Exists(marker)) {
            var channel = Path.GetDirectoryName(install);
            var runtime = channel is null ? null : Path.GetDirectoryName(channel);
            var data = runtime is null ? null : Path.GetDirectoryName(runtime);
            if (data is not null && runtime is not null && channel is not null && install != app && IsSlot(Path.GetFileName(install)) &&
                Path.GetFileName(channel).Equals(flavor, StringComparison.OrdinalIgnoreCase) &&
                Path.GetFileName(runtime).Equals("rt", StringComparison.OrdinalIgnoreCase) &&
                Path.GetFileName(data).Equals(DataDirectoryName, StringComparison.OrdinalIgnoreCase)) {
                root = Path.GetDirectoryName(data)!;
                cache = channel;
            } else {
                root = install;
                var identity = Path.Combine(install, "launcher.id");
                SafeFiles.NoLinks(identity);
                var inPortableDirect = channel is not null && Path.GetFileName(channel).Equals("portable", StringComparison.OrdinalIgnoreCase);
                var inPortableAntiCheat = flavor == "anticheat" &&
                    channel is not null && Path.GetFileName(channel).Equals("anticheat", StringComparison.OrdinalIgnoreCase) &&
                    runtime is not null && Path.GetFileName(runtime).Equals("portable", StringComparison.OrdinalIgnoreCase);
                legacy = install != app && IsSlot(Path.GetFileName(install)) &&
                    (inPortableDirect || inPortableAntiCheat) &&
                    HasLegacyBundleIdentity(identity);
            }
        } else if (File.Exists(Path.Combine(install, "launcher.id"))) root = install;
        var dataRoot = Path.Combine(root, DataDirectoryName);
        return new(root, install, dataRoot, Path.Combine(dataRoot, "state", flavor), cache, legacy);
    }

    public static bool IsSlot(string name) => name.Length is 16 or 64 && name.All(char.IsAsciiHexDigit);
    private static bool HasLegacyBundleIdentity(string path)
    {
        if (!File.Exists(path)) return false;
        SafeFiles.NoLinks(path);
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var marker = Encoding.UTF8.GetBytes(BundleMarker);
        if (stream.Length < marker.Length || stream.Length > marker.Length + 2) return false;
        Span<byte> bytes = stackalloc byte[marker.Length + 2];
        var length = (int)stream.Length;
        stream.ReadExactly(bytes[..length]);
        if (stream.ReadByte() != -1 || !bytes[..marker.Length].SequenceEqual(marker)) return false;
        var suffix = bytes[marker.Length..length];
        return suffix.Length == 0 || suffix.SequenceEqual("\n"u8) || suffix.SequenceEqual("\r\n"u8);
    }
    public string Warnings => (IsLegacyAppDataInstall ? LegacyWarning + " " : "") +
        (RootLocationGuard.IsOneDrive(LauncherRoot) ? "登录器位于 OneDrive 同步目录，.purplemagic 也会被同步占用，建议移至本机非同步目录。 " : "") +
        (LauncherRoot.Length > 115 ? "登录器路径较长，部分提权组件仍受路径长度限制，建议移至较短目录。" : "");
}

public sealed class RootLocationException(string message, Exception? inner = null) : IOException(message, inner);

public static class RootLocationGuard
{
    public const long InitialFreeBytes = 200L * 1024 * 1024;
    public const long ReuseFreeBytes = 50L * 1024 * 1024;
    private const string Marker = ".data-root.json";
    public static bool IsArchiveTemporary(string? path) => path is not null && Regex.IsMatch(path,
        @"(?i)(^|[\\/])(?:rar\$[^\\/]*|7z[^\\/]*|temp1_[^\\/]*|360zip[^\\/]*|haoziptemp[^\\/]*|bz[^\\/]*|wz[^\\/]*|bnz\.[^\\/]*)(?:[\\/]|$)");
    public static bool IsOneDrive(string path) => path.Split('\\', '/').Any(p => p.StartsWith("OneDrive", StringComparison.OrdinalIgnoreCase));
    public static bool LongPathsEnabled => OperatingSystem.IsWindows() &&
        Registry.GetValue(@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Control\FileSystem", "LongPathsEnabled", 0) is int value && value == 1;
    private static bool Under(string root, string parent) => !string.IsNullOrWhiteSpace(parent) &&
        (root.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(parent)), StringComparison.OrdinalIgnoreCase) ||
         root.StartsWith(Path.TrimEndingDirectorySeparator(Path.GetFullPath(parent)) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));

    // Called before any launcher-owned state/extraction. The test override only
    // permits temporary/system test roots; archive names and ownership still fail closed.
    public static string Validate(string launcherRoot, bool allowTempRoot, long minFreeBytes, bool allowLegacyLongPath = false) =>
        ValidateCore(launcherRoot, allowTempRoot, minFreeBytes, allowLegacyLongPath, LongPathsEnabled);

    internal static string ValidateCore(string launcherRoot, bool allowTempRoot, long minFreeBytes, bool allowLegacyLongPath, bool longPathsEnabled)
    {
        if (launcherRoot.StartsWith(@"\\", StringComparison.Ordinal))
            throw new RootLocationException(@"不支持从网络共享路径（\\...）直接运行登录器。请将客户端与登录器复制到本机普通目录（如 D:\Games\DNF）。");
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(launcherRoot));
        if (IsArchiveTemporary(root) || !allowTempRoot && Under(root, Path.GetTempPath()))
            throw new RootLocationException(@"检测到登录器正在压缩包临时目录中运行，无法保存运行文件与缓存。请先将完整客户端压缩包解压到本机普通目录（如 D:\Games\DNF），再打开 PurpleMagic.exe。");
        if (!allowTempRoot && new[] { Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86, Environment.SpecialFolder.Windows }
            .Any(folder => Under(root, Environment.GetFolderPath(folder))))
            throw new RootLocationException(@"登录器位于系统受保护目录。请将客户端与登录器整体移到普通可写目录（如 D:\Games\DNF）后重新打开。");
        if (root.Length > (allowLegacyLongPath ? 180 : 115) && !longPathsEnabled)
            throw new RootLocationException($"登录器所在目录路径过长（当前 {root.Length} 个字符），可能导致解压或自更新失败。请移动到较短目录后重新打开。");
        var data = Path.Combine(root, LauncherPaths.DataDirectoryName);
        try {
            SafeFiles.NoLinks(root); SafeFiles.NoLinks(data);
            if (!Directory.Exists(root) || File.Exists(data)) throw new RootLocationException("登录器目录不存在，或 .purplemagic 被同名文件占用。现有文件已保留，请检查目录。");
            var drive = new DriveInfo(Path.GetPathRoot(root)!);
            if (drive.AvailableFreeSpace < minFreeBytes)
                throw new RootLocationException($"当前目录所在磁盘（{drive.Name}）剩余 {drive.AvailableFreeSpace / (1024 * 1024)} MiB，至少需要 {minFreeBytes / (1024 * 1024)} MiB。请清理空间或移至其他磁盘。");
            // Serialize first-use ownership across Portable/Core without adding a
            // lock file to an unowned directory. No user content is adopted.
            var identity = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(data.ToUpperInvariant())));
            using var gate = new Mutex(false, (OperatingSystem.IsWindows() ? @"Local\" : "") + "PurpleMagic.Data.v1." + identity);
            var acquired = false;
            try {
                try { acquired = gate.WaitOne(TimeSpan.FromSeconds(15)); } catch (AbandonedMutexException) { acquired = true; }
                if (!acquired) throw new RootLocationException("本地数据目录正在初始化，请稍后重试。");
                SafeFiles.NoLinks(data);
                var marker = Path.Combine(data, Marker); SafeFiles.NoLinks(marker);
                if (Directory.Exists(data) && !File.Exists(marker) && Directory.EnumerateFileSystemEntries(data).Any())
                    throw new RootLocationException(".purplemagic 已有无法确认归属的内容，现有文件已保留。请先检查该目录。");
                if (File.Exists(marker)) {
                    using var stream = new FileStream(marker, FileMode.Open, FileAccess.Read, FileShare.Read);
                    if (stream.Length is <= 0 or > 1024) throw new JsonException();
                    using var doc = JsonDocument.Parse(stream);
                    if (doc.RootElement.GetProperty("format").GetInt32() != 1 || doc.RootElement.GetProperty("product").GetString() != "PurpleMagic-LocalData-v1") throw new JsonException();
                }
                Directory.CreateDirectory(data);
                using (var probe = new FileStream(Path.Combine(data, ".write-" + Guid.NewGuid().ToString("N")), FileMode.CreateNew,
                    FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose)) { probe.WriteByte(0); probe.Flush(true); }
                if (!File.Exists(marker)) SafeFiles.Atomic(marker, "{\"format\":1,\"product\":\"PurpleMagic-LocalData-v1\"}"u8.ToArray());
            } finally { if (acquired) gate.ReleaseMutex(); }
            return data;
        }
        catch (RootLocationException) { throw; }
        catch (Exception error) when (error is JsonException or KeyNotFoundException or InvalidOperationException) {
            throw new RootLocationException(".purplemagic 归属标记无效，现有文件已保留。请检查该目录。", error);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException or InvalidDataException) {
            throw new RootLocationException($"当前目录无法安全写入（Win32 {error.HResult & 0xffff}），可能是链接、只读磁盘或权限限制。本版本需要在当前目录创建 .purplemagic，不再回退到 C 盘。请移至可写位置，或检查目录权限与安全软件。", error);
        }
    }
}

// Only these fixed messages may cross the startup stderr/UI boundary. Never
// forward exception stacks, filesystem paths or arbitrary exception messages.
public static class StartupFailure
{
    public const string Prefix = "PM_STARTUP_ERROR:";
    public const string Generic = "无法初始化本地状态目录或登录器已在运行。请检查目录权限及运行进程。";
    private static readonly (string Start, string Summary)[] Known = [
        ("登录器所在目录路径过长", "登录器所在目录路径过长，请移动到较短目录后重新打开。"),
        ("不支持从网络共享路径", "不支持从网络共享目录运行登录器，请复制到本机普通目录。"),
        ("检测到登录器正在压缩包临时目录", "登录器正在临时目录中运行，请先完整解压到本机普通目录。"),
        ("登录器位于系统受保护目录", "登录器位于系统受保护目录，请移到普通可写目录。"),
        ("登录器目录不存在", "登录器目录不存在，或本地数据目录被同名文件占用。现有文件已保留。"),
        ("当前目录所在磁盘", "当前目录所在磁盘空间不足，请清理空间或移至其他磁盘。"),
        ("本地数据目录正在初始化", "本地数据目录正在初始化，请稍后重试。"),
        (".purplemagic 已有无法确认归属", "本地数据目录已有无法确认归属的内容，现有文件已保留。"),
        (".purplemagic 归属标记无效", "本地数据目录归属标记无效，现有文件已保留。"),
        ("当前目录无法安全写入", "当前目录无法安全写入，请检查链接、目录权限和安全软件，或移至可写位置。")
    ];
    public static string Describe(Exception error)
    {
        if (error is not RootLocationException) return Generic;
        return Known.FirstOrDefault(item => error.Message.StartsWith(item.Start, StringComparison.Ordinal)).Summary ?? Generic;
    }
    public static string Parse(string line)
    {
        if (line.Length > 256 || !line.StartsWith(Prefix, StringComparison.Ordinal)) return "";
        var message = line[Prefix.Length..];
        return message == Generic || Known.Any(item => item.Summary == message) ? message : "";
    }
}
