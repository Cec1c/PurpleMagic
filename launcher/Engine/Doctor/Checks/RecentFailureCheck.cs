using System.Text.RegularExpressions;
using System.Text.Json;
using Dnf90.Launcher.Diagnostics;
namespace Dnf90.Launcher.Doctor.Checks;
internal static class RecentFailureCheck
{
    internal static DoctorCheck[] Create(DoctorContext c) => [new("12_recent","最近失败与服务端回溯",_=>Task.FromResult(Check(c)))];
    internal static DoctorCard Check(DoctorContext c)
    {
        var messages=new List<string>();
        if(c.RecentFailure is {Length:>0}) messages.Add(c.RecentFailure);
        var path=Path.Combine(c.DataRoot,"portable-last-error.log");
        SafeFiles.NoLinks(path);
        if(File.Exists(path)&&new FileInfo(path).Length<16384&&File.GetLastWriteTimeUtc(path)>DateTime.UtcNow.AddDays(-7)) {
            var match=Regex.Match(File.ReadAllText(path),@"win32=(\d{1,5})");
            if(match.Success&&int.TryParse(match.Groups[1].Value,out var code)) messages.Add(ServerS5A3.LaunchErrors.Win32(code));
        }
        var storage=new DiagnosticStorage(Path.Combine(c.StateRoot,"diagnostics","logs"));
        var clip=c.Diagnostics.Clips.FirstOrDefault();
        if(clip is not null&&storage.ReadArchive(clip.SessionId) is { } archive) {
            foreach(var row in archive.Tail.Where(IsFailure).TakeLast(3)) {
                if(row.Reason=="process_exited"&&row.Fields.GetValueOrDefault("exit_code")?.Value is { } code) {
                    var exitCode=unchecked((uint)(long)code);
                    messages.Add(DateTimeOffset.TryParse(archive.Index.Summary.Integrity?.ProcessCreatedUtc,out var createdUtc)&&
                        DateTimeOffset.TryParse(row.Utc,out var exitUtc)&&exitUtc-createdUtc>TimeSpan.FromSeconds(15)
                        ? ServerS5A3.LaunchErrors.RuntimeExit(exitCode,exitUtc-createdUtc) : ServerS5A3.LaunchErrors.EarlyExit(exitCode));
                } else messages.Add("最近记录："+row.Reason);
            }
            if(archive.Index.Summary.Context?.Fields.GetValueOrDefault("party_udp_rejected_source")?.Value is { } rejected&&long.TryParse(rejected,out var n)&&n>0) messages.Add("服务端曾拒绝异源 UDP 数据。");
        }
        return DoctorText.Card("12_recent","最近失败与服务端回溯",messages.Count>0?"error":"passed",messages.Count>0?string.Join("\n",messages):"当前可读日志中未发现近期失败证据。","export_bundle");
    }
    internal static bool IsFailure(DiagnosticRecord row) => row.Reason=="business_disconnect" ||
        row.Reason=="process_exited" && row.Fields.GetValueOrDefault("exit_code")?.Value is { } code && code!=0 ||
        row.Reason=="native_exception" && row.Evidence?.Native?.Exception.FirstChance==false;
}
