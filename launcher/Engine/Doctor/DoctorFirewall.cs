using System.Text.Json;
using System.Text.Json.Serialization;
using System.Security.AccessControl;
using System.Security.Principal;
using ServerS5A3;
namespace Dnf90.Launcher.Doctor;
[JsonConverter(typeof(JsonStringEnumConverter<DoctorFirewallAction>))]
internal enum DoctorFirewallAction { EnsureDnfAllowRules, UndoOwnedDnfRules }
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record DoctorFirewallPlan(string PlanId,DoctorFirewallAction Action,string ExpiresUtc,string CanonicalExePath,string StateRoot,string BaselineFingerprint);
internal sealed record DoctorFirewallReceipt(string ExePath,string ExeHash,DoctorFirewallRule[] Rules);
internal interface IDoctorFirewall
{
    Task<DoctorFirewallState> Read(string path,CancellationToken token);
    Task<DoctorFirewallRule> Add(DoctorFirewallRule rule,CancellationToken token);
    Task RemoveExact(DoctorFirewallRule rule,CancellationToken token);
}
internal sealed class DoctorFirewall : IDoctorFirewall
{
    internal const string Owner="PurpleMagic.Doctor.Firewall.v1";
    internal static string Fingerprint(DoctorFirewallState state)=>Trust.Digest(JsonSerializer.SerializeToUtf8Bytes(state with {Rules=state.Rules.OrderBy(r=>r.Name,StringComparer.Ordinal).ThenBy(r=>r.Fingerprint,StringComparer.Ordinal).ToArray()},DoctorJson.Default.DoctorFirewallState));
    internal static void ValidatePlan(DoctorFirewallPlan p,DateTimeOffset now)
    {
        if(!Guid.TryParseExact(p.PlanId,"N",out _)||!Enum.IsDefined(p.Action)||!DateTimeOffset.TryParse(p.ExpiresUtc,out var until)||until<=now||until>now.AddSeconds(60)||
            !Path.IsPathFullyQualified(p.CanonicalExePath)||Path.GetFullPath(p.CanonicalExePath)!=p.CanonicalExePath||!(Path.GetFileName(p.CanonicalExePath).Equals("DNF.exe",StringComparison.OrdinalIgnoreCase)||Path.GetFileName(p.CanonicalExePath).Equals("ARAD.exe",StringComparison.OrdinalIgnoreCase))||
            !Path.IsPathFullyQualified(p.StateRoot)||!Trust.Hash(p.BaselineFingerprint))throw new InvalidDataException("修复计划无效或已过期，请重新检测。");
    }
    internal static void RequireNoBlock(DoctorFirewallState state)
    {
        if(state.PolicyBlocked||state.Rules.Any(r=>r.Source=="gpo"||r.Enabled&&r.Action=="block"))throw new InvalidOperationException("存在阻止规则或 GPO 限制，未覆盖任何策略，请联系管理员检查规则来源。");
    }
    internal static void RequireExactUndo(DoctorFirewallReceipt receipt,DoctorFirewallState current)
    {
        ValidateReceipt(receipt);
        foreach(var expected in receipt.Rules) {
            var actual=current.Rules.Where(r=>r.Name==expected.Name).ToArray();
            if(expected.Grouping!=Owner||!expected.Name.StartsWith(Owner+".",StringComparison.Ordinal)||
                expected.Description!=Owner+":"+receipt.ExeHash||expected.ApplicationName!=receipt.ExePath||expected.Action!="allow"||expected.Source!="local"||
                actual.Length!=1||actual[0].Fingerprint!=expected.Fingerprint)throw new InvalidOperationException("自建防火墙规则已被修改或缺失，撤销已停止，原策略保留。");
        }
    }
    internal static void ValidateReceipt(DoctorFirewallReceipt receipt)
    {
        if(!Trust.Hash(receipt.ExeHash)||!Path.IsPathFullyQualified(receipt.ExePath)||receipt.Rules is null||receipt.Rules.Length>4||
            receipt.Rules.Select(x=>x.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count()!=receipt.Rules.Length)
            throw new InvalidDataException("防火墙回执无效。");
    }
    internal static async Task<DoctorFirewallReceipt> Execute(DoctorFirewallPlan plan,PlayerProfile trusted,IDoctorFirewall store,DoctorFirewallReceipt? previous,
        Action<DoctorFirewallReceipt> persist,CancellationToken token)
    {
        ValidatePlan(plan,DateTimeOffset.UtcNow);
        var path=Path.Combine(plan.StateRoot,"bootstrap.json");SafeFiles.NoLinks(path);
        using var metadata=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read);
        if(metadata.Length>Trust.MaxMetadata)throw new InvalidDataException();var data=new byte[(int)metadata.Length];metadata.ReadExactly(data);
        var profile=Trust.Verify(data,trusted).Profile;
        using var identity=new DoctorFileIdentity(plan.CanonicalExePath,profile);
        var state=await store.Read(plan.CanonicalExePath,token);
        if(Fingerprint(state)!=plan.BaselineFingerprint)throw new InvalidOperationException("检测后防火墙状态已变化，请重新检测。");
        if(plan.Action==DoctorFirewallAction.UndoOwnedDnfRules) {
            if(previous is null||previous.ExePath!=plan.CanonicalExePath)throw new InvalidOperationException("没有可验证的自建规则回执。");
            RequireExactUndo(previous,state);
            foreach(var rule in previous.Rules)await store.RemoveExact(rule,token); // provider checks again immediately before each removal
            var empty=previous with {Rules=[]};persist(empty);return empty;
        }
        RequireNoBlock(state);
        DoctorFirewallReceipt receipt;
        if(previous is {Rules.Length:>0}) {
            ValidateReceipt(previous);
            if(previous.ExePath!=plan.CanonicalExePath||previous.ExeHash!=identity.Hash||previous.Rules.Length!=4)throw new InvalidDataException("防火墙回执与当前客户端不符。");
            // A persisted intent whose Add never ran can be completed. An existing
            // rule must still match every original field before any mutation.
            RequireExactUndo(previous with {Rules=previous.Rules.Where(r=>state.Rules.Any(s=>s.Name==r.Name)).ToArray()},state);
            receipt=previous;
        } else {
            if(state.Rules.Any(r=>r.Grouping==Owner))throw new InvalidOperationException("存在缺少回执的自建规则，请联系管理员检查。");
            receipt=new(plan.CanonicalExePath,identity.Hash,(from direction in new[]{"in","out"} from protocol in new[]{"6","17"}
                select new DoctorFirewallRule(Owner+"."+Guid.NewGuid().ToString("N"),"allow",direction,true,protocol,"7","*",profile.GameHost,"*","*","all","",false,
                    plan.CanonicalExePath,Owner,Owner+":"+identity.Hash,"","","0","","","","","0","local")).ToArray());
            persist(receipt); // Persist all four intents before the first Add.
        }
        foreach(var rule in receipt.Rules) {
            if(state.Rules.Any(r=>r.Name==rule.Name))continue;
            var created=await store.Add(rule,token);
            if(created.Fingerprint!=rule.Fingerprint)throw new InvalidOperationException("创建后的策略发生漂移，已保留原始回执。");
        }
        return receipt;
    }
    public Task<DoctorFirewallState> Read(string path,CancellationToken token)=>DoctorSystem.Firewall(Path.GetDirectoryName(path)!,token,ClientProfileSpec.Resolve(Path.GetFileName(path).Equals("ARAD.exe",StringComparison.OrdinalIgnoreCase)?"s5a9":"s5a3"));
    public async Task<DoctorFirewallRule> Add(DoctorFirewallRule rule,CancellationToken token)
    {
        var result=await DoctorSystem.Run(DoctorSystem.FirewallMutation,new(rule.ApplicationName,"create",rule),token);
        var state=await Read(rule.ApplicationName,token);
        var created=state.Rules.Single(x=>x.Name==rule.Name);
        if(created.Fingerprint!=rule.Fingerprint)throw new InvalidOperationException("新建规则的实际策略与计划不符，已保留回执供管理员检查。");
        return created;
    }
    public async Task RemoveExact(DoctorFirewallRule rule,CancellationToken token)=>_ = await DoctorSystem.Run(DoctorSystem.FirewallMutation,new(rule.ApplicationName,"remove",rule),token);

    // Only elevated helper writes original receipts. Standard users can read but
    // cannot replace policy fingerprints to authorize deletion after admin drift.
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    internal static string ReceiptDirectory()
    {
        var path=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),Owner);
        SafeFiles.NoLinks(path);var directory=new DirectoryInfo(path);
        var admin=new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid,null);var system=new SecurityIdentifier(WellKnownSidType.LocalSystemSid,null);
        var readers=new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid,null);
        if(!directory.Exists) {
            var acl=new DirectorySecurity();acl.SetAccessRuleProtection(true,false);acl.SetOwner(admin);
            foreach(var sid in new[]{admin,system})acl.AddAccessRule(new FileSystemAccessRule(sid,FileSystemRights.FullControl,InheritanceFlags.ContainerInherit|InheritanceFlags.ObjectInherit,PropagationFlags.None,AccessControlType.Allow));
            acl.AddAccessRule(new FileSystemAccessRule(readers,FileSystemRights.ReadAndExecute,InheritanceFlags.ContainerInherit|InheritanceFlags.ObjectInherit,PropagationFlags.None,AccessControlType.Allow));
            directory.Create(acl);
        }
        var current=directory.GetAccessControl();
        if(current.GetOwner(typeof(SecurityIdentifier)) is not { } owner || !owner.Equals(admin))throw new InvalidDataException("防火墙回执目录归属异常。");
        foreach(FileSystemAccessRule rule in current.GetAccessRules(true,true,typeof(SecurityIdentifier)))
            if(rule.AccessControlType==AccessControlType.Allow&&!rule.IdentityReference.Equals(admin)&&!rule.IdentityReference.Equals(system)&&
                (rule.FileSystemRights&(FileSystemRights.Write|FileSystemRights.Delete|FileSystemRights.DeleteSubdirectoriesAndFiles|FileSystemRights.ChangePermissions|FileSystemRights.TakeOwnership))!=0)
                throw new InvalidDataException("防火墙回执目录可被外部改写，已停止修复。");
        return path;
    }
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    internal static void ValidateReceiptFile(string path)
    {
        SafeFiles.NoLinks(path);
        var security=new FileInfo(path).GetAccessControl();
        var admin=new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid,null);
        var system=new SecurityIdentifier(WellKnownSidType.LocalSystemSid,null);
        if(security.GetOwner(typeof(SecurityIdentifier)) is not { } owner||(!owner.Equals(admin)&&!owner.Equals(system)))throw new InvalidDataException("回执所有者异常。");
        foreach(FileSystemAccessRule rule in security.GetAccessRules(true,true,typeof(SecurityIdentifier)))
            if(rule.AccessControlType==AccessControlType.Allow&&!rule.IdentityReference.Equals(admin)&&!rule.IdentityReference.Equals(system)&&
                (rule.FileSystemRights&(FileSystemRights.Write|FileSystemRights.Delete|FileSystemRights.ChangePermissions|FileSystemRights.TakeOwnership))!=0)
                throw new InvalidDataException("回执可被外部改写。");
    }
}
