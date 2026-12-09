using System.Text;
using System.Text.RegularExpressions;

namespace Dnf90.Launcher.Diagnostics;

internal static class NativeClientLog
{
    // Native logs can contain passwords, command lines and player identifiers.
    // Export only bounded structural facts; arbitrary source text is never copied.
    internal static string Project(string text)
    {
        var lines = text.Split('\n').Take(512).ToArray();
        var isolation = lines.Count(line => line.Contains("D95 isolation:", StringComparison.Ordinal));
        var codes = lines.SelectMany(line => Regex.Matches(line, @"(?i)\b(?:error|exit|exception)(?:\s+code)?\s*[:=]\s*(0x[0-9a-f]{8})\b"))
            .Select(match => match.Groups[1].Value.ToUpperInvariant()).Distinct().Take(8);
        return $"d95_native.log（导出时当前文件，可能包含其他游戏会话）：已采集 {lines.Length} 行摘要；隔离事件 {isolation}；错误码 {string.Join(", ", codes)}。\n";
    }

    internal static string Summary(string directory)
    {
        try {
            var path = SafeFiles.Target(directory, "d95_native.log");
            if (!File.Exists(path)) return "d95_native.log：未生成。\n";
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var bytes = new byte[64 * 1024]; var count = file.Read(bytes);
            return Project(Encoding.UTF8.GetString(bytes, 0, count));
        } catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException) {
            return "d95_native.log：无法安全读取。\n";
        }
    }
}
