using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using ServerS5A3;
using Dnf90.Launcher.Doctor.Checks;
namespace Dnf90.Launcher.Doctor;

internal sealed class DoctorFixer
{
    private sealed record ClosePlan(string Id, string Directory, DateTimeOffset Expires, DoctorProcess[] Processes, bool Force);
    private ClosePlan? closePlan;
    internal static string InstallRoot => Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, ".."));
    internal static string? CacheRoot => LauncherPaths.ResolveFromAppDirectory(AppContext.BaseDirectory, LauncherBuild.Flavor).PortableCacheRoot;
    internal static FileStream InstallGate(string root)
    {
        BundleInstaller.ValidateRoot(root);
        var path = Path.Combine(root, ".launcher-install.lock"); SafeFiles.NoLinks(path);
        return new(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }
    internal static void RequireClient(string path, ClientProfileSpec? spec = null)
    {
        if (!ClientDirectoryDiscovery.Resolve(path, spec: spec).IsValid) throw new InvalidOperationException("请先选择完整客户端目录。");
        SafeFiles.NoLinks(path);
    }
    internal static bool Matches(DoctorProcess expected, DoctorProcess current, bool sameUser) => sameUser &&
        expected.Pid == current.Pid && expected.Created == current.Created &&
        Path.GetFullPath(expected.Path).Equals(Path.GetFullPath(current.Path), StringComparison.OrdinalIgnoreCase);
    internal static Process OpenVerified(DoctorProcess expected)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        var process = Process.GetProcessById(expected.Pid);
        try {
            _ = process.Handle; // Keep the exact kernel object alive through the action.
            using var self = Process.GetCurrentProcess();
            var current = new DoctorProcess(process.Id, process.StartTime.ToUniversalTime().ToFileTimeUtc(), process.MainModule?.FileName ?? "", process.Responding);
            if (!Matches(expected, current, DoctorElevatedHelper.SameUser(process)) || process.SessionId != self.SessionId)
                throw new InvalidOperationException("进程身份已变化，已停止关闭。");
            SafeFiles.NoLinks(current.Path); return process;
        } catch { process.Dispose(); throw; }
    }
    internal async Task<DoctorFixReceipt> Close(DoctorContext context, DoctorFixRequest request, string? install = null)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        RequireClient(context.ClientDirectory, context.Profile.ClientSpec);
        var directory = Path.GetFullPath(context.ClientDirectory);
        if (!request.Confirmed) {
            var targets = RuntimeAndProcessCheck.GameProcesses(directory, context.Profile.ClientSpec);
            foreach (var target in targets) using (OpenVerified(target)) { }
            closePlan = targets.Length == 0 ? null : new(Guid.NewGuid().ToString("N"), directory, DateTimeOffset.UtcNow.AddSeconds(60), targets, false);
            return new("close_processes", targets.Length == 0, targets.Length == 0 ? "没有匹配的游戏进程。" : Describe(targets) + "\n确认后将发送正常关闭请求。", DateTimeOffset.UtcNow.ToString("O"), closePlan?.Id);
        }
        var plan = closePlan; closePlan = null;
        if (plan is null || plan.Id != request.ConfirmationId || plan.Expires <= DateTimeOffset.UtcNow || plan.Directory != directory)
            throw new InvalidOperationException("进程关闭确认已过期，请重新检查进程。");
        using var locks = new RepairLocks(directory, install ?? context.Paths.InstallRoot, context.Paths.PortableCacheRoot);
        if (File.Exists(Path.Combine(directory, ".dnf90-update/journal.json")) || File.Exists(Path.Combine(locks.Install, ".launcher-update.json")))
            throw new InvalidOperationException("存在更新事务，请先恢复更新。");
        var opened = new List<Process>();
        try {
            // Validate every target before closing any; never enumerate replacement targets.
            foreach (var target in plan.Processes) {
                try { opened.Add(OpenVerified(target)); } catch (ArgumentException) { }
            }
            if (plan.Force) {
                foreach (var process in opened) {
                    if (process.HasExited) continue;
                    var expected = plan.Processes.Single(p => p.Pid == process.Id);
                    if (!Matches(expected, new(process.Id, process.StartTime.ToUniversalTime().ToFileTimeUtc(), process.MainModule?.FileName ?? "", process.Responding), DoctorElevatedHelper.SameUser(process)))
                        throw new InvalidOperationException("进程身份已变化。");
                    if (!TerminateProcess(process.Handle, 1)) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
                }
                return new("close_processes", true, "已强制结束再次确认的游戏进程。", DateTimeOffset.UtcNow.ToString("O"));
            }
            foreach (var process in opened) if (!process.HasExited) process.CloseMainWindow();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try { await Task.WhenAll(opened.Select(p => p.WaitForExitAsync(timeout.Token))); } catch (OperationCanceledException) { }
            var remaining = plan.Processes.Where(p => opened.Any(o => o.Id == p.Pid && !o.HasExited)).ToArray();
            if (remaining.Length == 0) return new("close_processes", true, "游戏进程已正常退出。", DateTimeOffset.UtcNow.ToString("O"));
            closePlan = new(Guid.NewGuid().ToString("N"), directory, DateTimeOffset.UtcNow.AddSeconds(60), remaining, true);
            return new("close_processes", false, Describe(remaining) + "\n正常关闭等待已结束。强制结束会丢失未保存内容，请再次确认。", DateTimeOffset.UtcNow.ToString("O"), closePlan.Id);
        } finally { foreach (var process in opened) process.Dispose(); }
    }
    private static string Describe(DoctorProcess[] targets) => string.Join("\n", targets.Select(p => $"{Path.GetFileName(p.Path)} · PID {p.Pid} · 创建于 {DateTime.FromFileTimeUtc(p.Created):O}"));

    // Acquire every lock before Recover or quarantine. Disposal unwinds partial acquisition.
    internal sealed class RepairLocks : IDisposable
    {
        private FileStream? prepare, install;
        internal FileTransaction Client { get; private set; } = null!;
        internal string Install { get; }
        internal string? PortableCache { get; }
        internal RepairLocks(string client, string root, string? cache)
        {
            Install = Path.GetFullPath(root); cache = cache is null ? null : Path.TrimEndingDirectorySeparator(Path.GetFullPath(cache));
            try {
                RequireClient(client); SafeFiles.NoLinks(Install); if (cache is not null) SafeFiles.NoLinks(cache);
                if (cache is not null && string.Equals(Path.GetDirectoryName(Install), cache, StringComparison.OrdinalIgnoreCase)) {
                    ValidatePortable(Install, cache);
                    var path = Path.Combine(cache, "." + Path.GetFileName(Install) + ".prepare.lock"); SafeFiles.NoLinks(path);
                    prepare = new(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); PortableCache = cache;
                }
                install = InstallGate(Install);
                if (PortableCache is not null) ValidatePortable(Install, PortableCache);
                SafeFiles.NoLinks(Path.Combine(client, ".dnf90-update", "update.lock"));
                Client = new(client);
            } catch { Dispose(); throw; }
        }
        public void Dispose() { Client?.Dispose(); install?.Dispose(); prepare?.Dispose(); }
    }
    internal static void ValidatePortable(string install, string cache)
    {
        SafeFiles.NoLinks(install); SafeFiles.NoLinks(cache);
        var hash = Path.GetFileName(install);
        if (!LauncherPaths.IsSlot(hash) || !string.Equals(Path.GetDirectoryName(install), cache, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("便携缓存归属无法确认。");
        BundleInstaller.ValidateRoot(install);
        var marker = Path.Combine(install, ".portable.json"); SafeFiles.NoLinks(marker);
        using var source = new FileStream(marker, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (source.Length is <= 0 or > 16384) throw new InvalidDataException("便携元数据损坏，现有文件已保留。");
        using var metadata = JsonDocument.Parse(source);
        var fullHash = metadata.RootElement.GetProperty("payloadSha256").GetString() ?? "";
        if (metadata.RootElement.GetProperty("product").GetString() != "DNF90-Portable-v1" || !Trust.Hash(fullHash) || !fullHash.StartsWith(hash, StringComparison.Ordinal) ||
            !Version.TryParse(metadata.RootElement.GetProperty("version").GetString(), out _)) throw new InvalidDataException("便携目录归属无法确认。");
    }
    internal static DoctorFixReceipt Clean(DoctorContext context, string? install = null, string? cache = null, Action? requireNoGames = null)
    {
        using var locks = new RepairLocks(context.ClientDirectory, install ?? context.Paths.InstallRoot, cache ?? context.Paths.PortableCacheRoot);
        (requireNoGames ?? (() => LauncherEngine.RequireNoGames(context.Profile.ClientSpec)))();
        var journal = Path.Combine(locks.Install, ".launcher-update.json"); SafeFiles.NoLinks(journal);
        if (File.Exists(journal)) BundleProcesses.RequireExclusive(Path.Combine(locks.Install, "app"));
        locks.Client.Recover();
        if (File.Exists(journal)) BundleInstaller.Recover(locks.Install);
        if (locks.PortableCache is { } root) {
            var hash = Path.GetFileName(locks.Install);
            foreach (var stage in Directory.EnumerateDirectories(root, hash + ".stage-*", SearchOption.TopDirectoryOnly).Take(64)) {
                var suffix = Path.GetFileName(stage)[(hash.Length + 7)..];
                if (suffix.Length is 12 or 32 && suffix.All(char.IsAsciiHexDigit)) Quarantine(stage);
            }
        }
        return new("clean_cache", true, "已恢复更新事务；可验证的孤儿缓存已隔离保留。", DateTimeOffset.UtcNow.ToString("O"));
    }
    internal static void Quarantine(string stage)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        var held = new List<IDisposable>(); var count = 0;
        try {
            void Walk(string directory, int depth) {
                if (depth > 16 || ++count > 2000) throw new InvalidDataException("孤儿目录超过安全检查上限，已保留。");
                SafeFiles.NoLinks(directory);
                var changed = Directory.GetLastWriteTimeUtc(directory);
                var entries = Directory.EnumerateFileSystemEntries(directory).Take(2001).ToArray();
                if (entries.Length > 2000) throw new InvalidDataException("孤儿目录超过安全检查上限，已保留。");
                // Read + DELETE, sharing DELETE only; active files, modules and cwd
                // handles must release first. Keep the namespace pinned until rename.
                var handle = CreateFile(Extended(directory), 0x80010000, 4, 0, 3, 0x02200000, 0);
                if (handle.IsInvalid) { handle.Dispose(); throw new IOException("缓存目录仍被占用，已保留。"); }
                held.Add(handle); SafeFiles.NoLinks(directory);
                if (Directory.GetLastWriteTimeUtc(directory) != changed) throw new IOException("缓存目录在检查时变化，已保留。");
                foreach (var entry in entries) {
                    SafeFiles.NoLinks(entry);
                    if (Directory.Exists(entry)) Walk(entry, depth + 1);
                    else {
                        if (++count > 2000) throw new InvalidDataException("孤儿目录超过安全检查上限，已保留。");
                        held.Add(new FileStream(entry, FileMode.Open, FileAccess.Read, FileShare.Delete));
                    }
                }
            }
            Walk(stage, 0);
            // Windows refuses a directory rename while any child handle is open,
            // including our own. Release only those handles after the exclusive
            // reference check. The prepare lock and root handle stay held; the
            // kernel rename refuses newly opened child references as well.
            foreach (var child in held.Skip(1)) child.Dispose();
            // Rename through the already verified DELETE-capable directory handle;
            // reopening by name would conflict with our own deny-read lock.
            var target = Path.GetFullPath(stage + ".quarantine-" + Guid.NewGuid().ToString("N"));
            SafeFiles.NoLinks(target);
            var bytes = System.Text.Encoding.Unicode.GetBytes(Extended(target));
            var offset = IntPtr.Size == 8 ? 20 : 12;
            var buffer = Marshal.AllocHGlobal(offset + bytes.Length + 2);
            try {
                for (var n = 0; n < offset; n++) Marshal.WriteByte(buffer, n, 0);
                Marshal.WriteInt32(buffer, offset - 4, bytes.Length);
                Marshal.Copy(bytes, 0, buffer + offset, bytes.Length);
                Marshal.WriteInt16(buffer, offset + bytes.Length, 0);
                if (!SetFileInformationByHandle((SafeFileHandle)held[0], 3, buffer, (uint)(offset + bytes.Length + 2)))
                    throw new IOException("孤儿目录仍被引用，未隔离。", new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error()));
            } finally { Marshal.FreeHGlobal(buffer); }
        } finally { foreach (var handle in held) handle.Dispose(); }
    }
    private static string Extended(string path) => path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path : path.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + path[2..] : @"\\?\" + path;
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool TerminateProcess(nint process, uint code);
    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string name, uint access, uint share, nint security, uint creation, uint flags, nint template);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle file, int informationClass, nint information, uint size);
}
