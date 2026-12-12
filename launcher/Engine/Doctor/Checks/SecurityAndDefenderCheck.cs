namespace Dnf90.Launcher.Doctor.Checks;
internal static class SecurityAndDefenderCheck
{
    internal static DoctorCheck[] Create(DoctorContext c) => [new("03_security","杀软与 Defender 隔离",async token=>Describe(await DoctorSystem.Security(c.ClientDirectory,token,c.Profile.ClientSpec)))];
    internal static DoctorCard Describe(SecurityFacts f) => f.Blocked
        ? DoctorText.Card("03_security","杀软与 Defender 隔离","error","近期发现目标客户端的安全拦截记录，请查看 Windows 安全中心。","open_security","copy_path")
        : !f.DefenderAvailable||!f.AntivirusAvailable ? DoctorText.Skip("03_security","杀软与 Defender 隔离","Defender 或 SecurityCenter2 无法读取，未确认是否存在拦截。")
        : DoctorText.Card("03_security","杀软与 Defender 隔离",f.ThirdParty?"info":"passed",f.ThirdParty?"检测到第三方安全软件（未见本客户端拦截记录）；若游戏启动异常可核对其隔离区。":"可用的安全记录中未发现本客户端拦截。","open_security","copy_path");
}
