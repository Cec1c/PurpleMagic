using System.Text.Json;
using Dnf90.Launcher.Diagnostics;
namespace Dnf90.Launcher.Doctor;

internal static class DoctorBundle
{
    internal static byte[] Encode(DoctorReport report)
    {
        static string Clean(string s) => DoctorText.Clean(s).Substring(0, Math.Min(500, DoctorText.Clean(s).Length));
        var safe = report with {
            Cards = report.Cards.Take(12).Select(c => c with { Message = Clean(c.Message) }).ToArray(),
            Repairs = report.Repairs.TakeLast(12).Select(r => r with { Message = Clean(r.Message), ConfirmationId = null }).ToArray()
        };
        var bytes = DiagnosticPrivacy.Json(JsonSerializer.SerializeToUtf8Bytes(safe, DoctorJson.Default.DoctorReport));
        Validate(bytes); return bytes;
    }
    internal static void Validate(byte[] bytes)
    {
        if (bytes.Length > 128 * 1024) throw new InvalidDataException("体检报告超过大小限制。");
        using var doc = JsonDocument.Parse(bytes); DiagnosticContextPolicy.CheckJson(doc.RootElement);
        var report = JsonSerializer.Deserialize(bytes, DoctorJson.Default.DoctorReport) ?? throw new InvalidDataException();
        if (!Guid.TryParseExact(report.ScanId, "N", out _) || report.Running || report.Cards.Length > 12 || report.Repairs.Length > 12 ||
            report.Cards.Any(c => c.Status is not ("error" or "warning" or "skipped" or "info" or "passed") || c.Message.Length > 500) ||
            report.Repairs.Any(r => r.ConfirmationId is not null || r.Message.Length > 500)) throw new InvalidDataException("体检报告格式无效。");
    }
}
