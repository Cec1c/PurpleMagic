namespace Dnf90.Launcher.Doctor.Checks;
internal static class FirewallCheck
{
    internal static DoctorCheck[] Create(DoctorContext c) => [new("04_firewall","Windows 防火墙",async token=> {
        var state=await DoctorSystem.Firewall(c.ClientDirectory,token,c.Profile.ClientSpec);
        return Describe(state);
    })];
    internal static DoctorCard Describe(DoctorFirewallState state)
    {
        if(state.PolicyBlocked||state.Rules.Any(x=>x.Source=="gpo"||x.Enabled&&x.Action=="block"))
            return DoctorText.Card("04_firewall","Windows 防火墙","error","存在阻止规则或组策略限制："+string.Join("、",state.Rules.Where(x=>x.Action=="block"||x.Source=="gpo").Take(3).Select(x=>x.Name+" ["+x.Source+"]"))+"。请由管理员检查策略来源。");
        return DoctorText.Card("04_firewall","Windows 防火墙",state.Rules.Any(x=>x.Enabled&&x.Action=="allow")?"passed":"warning",
            state.Rules.Any(x=>x.Enabled&&x.Action=="allow")?"已找到客户端放行规则。":"尚未找到客户端放行规则。","firewall_allow","firewall_undo");
    }
}
