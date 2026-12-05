using System.Text.Json.Serialization;
using ServerS5A3;
using Dnf90.Launcher.Diagnostics;

namespace Dnf90.Launcher.Doctor;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record DoctorCard(string Id, string Title, string Status, string Message, string[] Actions);
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record DoctorFixReceipt(string Action, bool Succeeded, string Message, string Utc, string? ConfirmationId = null);
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record DoctorReport(string ScanId, string StartedUtc, string? CompletedUtc, bool Running, DoctorCard[] Cards, DoctorFixReceipt[] Repairs)
{
    public string Summary => "PurpleMagic 错误诊断 · " + DateTimeOffset.Parse(StartedUtc).ToOffset(TimeSpan.FromHours(8)).ToString("yyyy-MM-dd HH:mm:ss zzz") + "\n" +
        string.Join("\n", Cards.Select(c => $"{c.Title}：{c.Message}"));
}
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record DoctorFixRequest(string Action, bool Confirmed = false, string? ConfirmationId = null);
internal sealed record DoctorContext(PlayerProfile Profile, string ClientDirectory, string StateRoot, ContentRelease? Content,
    DiagnosticStatus Diagnostics, string? RecentFailure = null, DiagnosticGrant? NetcheckGrant = null, string? FocusedCheck = null,
    LauncherPaths? LocalPaths = null)
{
    internal LauncherPaths Paths => LocalPaths ?? LauncherPaths.ResolveFromAppDirectory(AppContext.BaseDirectory, LauncherBuild.Flavor);
    internal string DataRoot => Paths.DataRoot;
}
internal sealed record DoctorCheck(string Id, string Title, Func<CancellationToken, Task<DoctorCard>> Run);
internal sealed record SecurityFacts(bool DefenderAvailable, bool AntivirusAvailable, bool Blocked, bool ThirdParty);
internal sealed record DoctorProcess(int Pid, long Created, string Path, bool Responding);
internal static class DoctorText
{
    internal static DoctorCard Card(string id, string title, string status, string message, params string[] actions) => new(id, title, status, Clean(message), actions);
    internal static DoctorCard Skip(string id, string title, string why = "检查超时或系统服务不可用，已跳过。") => Card(id,title,"skipped",why);
    internal static string Clean(string value) => DiagnosticPrivacy.Text(new string(value.Where(c => !char.IsControl(c) || c == '\n').Take(2000).ToArray()));
    internal static int Rank(string state) => state switch { "error" => 0, "warning" => 1, "skipped" => 2, "info" => 3, _ => 4 };
}
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(DoctorReport))]
[JsonSerializable(typeof(DoctorFixRequest))]
[JsonSerializable(typeof(DoctorFixReceipt))]
[JsonSerializable(typeof(SecurityFacts))]
[JsonSerializable(typeof(DoctorFirewallRule))]
[JsonSerializable(typeof(DoctorFirewallState))]
[JsonSerializable(typeof(DoctorSystemRequest))]
[JsonSerializable(typeof(DoctorUdpGrant))]
[JsonSerializable(typeof(DoctorUdpRequest))]
[JsonSerializable(typeof(DoctorFirewallPlan))]
[JsonSerializable(typeof(DoctorFirewallReceipt))]
internal partial class DoctorJson : JsonSerializerContext { }
