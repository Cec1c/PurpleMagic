using System.ComponentModel;
using Dnf90.Launcher;

namespace Dnf90.Portable;

internal static class PortableErrors
{
    internal static int Code(Exception error) => error is Win32Exception native ? native.NativeErrorCode : error.HResult & 0xffff;
    internal static string Describe(Exception error) => error is PortableMetadataException ? error.Message : Code(error) switch {
        112 => "磁盘空间不足（Win32 112）。请为系统盘和便携缓存所在磁盘释放空间后重试。",
        225 or 226 => $"安全软件阻止或移除了运行文件（Win32 {Code(error)}）。请查看保护历史记录，核对官方来源后重新下载完整便携包。",
        32 or 33 => $"运行文件持续被占用（Win32 {Code(error)}）。请等待更新或安全软件扫描结束，再重新打开。现有文件已保留。",
        5 => "无法访问便携缓存（Win32 5）。请检查当前用户的目录权限和安全软件拦截记录。",
        _ when error is InvalidDataException => "便携包或运行文件校验失败，请重新下载完整便携包。现有配置和已更新程序已保留。",
        _ => "运行文件无法准备，请检查本机目录权限、剩余空间及是否正在更新。现有文件已保留。"
    };

    internal static void WriteLog(Exception error, string? localRoot = null)
    {
        try {
            var root = Path.Combine(localRoot ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DNF90Launcher");
            var path = Path.Combine(root, "portable-last-error.log");
            SafeFiles.NoLinks(path); Directory.CreateDirectory(root);
            // Only fixed advice, exception type and numeric codes, never raw exception data.
            var text = $"{DateTimeOffset.UtcNow:O}\ntype={error.GetType().Name} hresult=0x{error.HResult:X8} win32={Code(error)}\n{Describe(error)}\n";
            SafeFiles.Atomic(path, System.Text.Encoding.UTF8.GetBytes(text));
        }
        catch (Exception failure) when (failure is IOException or InvalidDataException or UnauthorizedAccessException or System.Security.SecurityException) { }
    }
}
