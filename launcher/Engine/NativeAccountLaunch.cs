using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using ServerS5A3;

namespace Dnf90.Launcher;

// A user-local, server-scoped admission lock plus exact process generation record.
// The record survives launcher exit; no credential or account name is stored.
internal sealed class NativeAccountLaunch : IDisposable
{
    private readonly FileStream gate;
    private readonly string receipt;
    internal static string Key(PlayerProfile profile, string account) => Trust.Digest(Encoding.UTF8.GetBytes(
        profile.ClientSpec.Id + "\n" + profile.GameHost + "\n" + profile.BootstrapPort.ToString(CultureInfo.InvariantCulture) + "\n" + account.ToLowerInvariant()));
    internal NativeAccountLaunch(PlayerProfile profile, string account, string? root = null)
    {
        if (!profile.ClientSpec.IsS5A9) throw new InvalidDataException("客户端类型无效。");
        root ??= Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PurpleMagic", "launches", "s5a9");
        SafeFiles.NoLinks(root); Directory.CreateDirectory(root);
        var key = Key(profile, account); receipt = SafeFiles.Target(root, key + ".process");
        try { gate = new FileStream(SafeFiles.Target(root, key + ".lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException) { throw new InvalidOperationException("该账号正在启动，请稍候。"); }
        try {
            if (!File.Exists(receipt)) return;
            if (new FileInfo(receipt).Length > 128) throw new InvalidDataException("账号启动记录无效，请联系管理员。");
            var parts = File.ReadAllText(receipt).Split(' ');
            if (parts.Length != 2 || !int.TryParse(parts[0], out var pid) || !long.TryParse(parts[1], out var created))
                throw new InvalidDataException("账号启动记录无效，请联系管理员。");
            Process? process = null;
            try { process = Process.GetProcessById(pid); } catch (ArgumentException) { }
            using (process) {
                if (process is null) return;
                bool active;
                try {
                    // Unrelated protected processes can reuse a stale PID. Compare
                    // the snapshot name before opening handles for exit/start time.
                    if (!process.ProcessName.Equals(profile.ClientSpec.ProcessName, StringComparison.OrdinalIgnoreCase)) return;
                    active = !process.HasExited && process.StartTime.ToUniversalTime().ToFileTimeUtc() == created;
                } catch (Exception error) when (error is InvalidOperationException or ArgumentException) { return; }
                catch (Win32Exception) {
                    throw new InvalidOperationException("该账号可能已在其他权限的游戏客户端中运行，请先关闭游戏后重试。");
                }
                if (active) throw new InvalidOperationException("该账号已经启动，请使用另一个账号。");
            }
        } catch { gate.Dispose(); throw; }
    }
    internal void Started(Process process)
    {
        try {
            if (process.HasExited) return;
            SafeFiles.Atomic(receipt, Encoding.ASCII.GetBytes(process.Id.ToString(CultureInfo.InvariantCulture) + " " +
                process.StartTime.ToUniversalTime().ToFileTimeUtc().ToString(CultureInfo.InvariantCulture)));
        } catch {
            // A newly created process must not survive an admission-record failure.
            if (LauncherEngine.HasProcessExited(process)) return;
            try { process.Kill(); }
            catch (Exception error) when (error is InvalidOperationException or Win32Exception) {
                if (LauncherEngine.HasProcessExited(process)) return;
                throw new InvalidOperationException("无法保存账号启动记录，请先关闭本次游戏后重试。");
            }
            throw new IOException("无法保存账号启动记录，本次游戏进程已关闭，请重试。");
        }
    }
    public void Dispose() => gate.Dispose();
}
