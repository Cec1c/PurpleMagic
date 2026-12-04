using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using ServerS5A3;
namespace Dnf90.Launcher.Doctor;
public static class DoctorElevatedHelper
{
    private const string Prefix="PurpleMagic.Doctor.";
    internal static bool ValidArguments(string[] args)=>args.Length==4&&args[0]=="--doctor-fix"&&args[1].StartsWith(Prefix,StringComparison.Ordinal)&&
        args[1].Length==Prefix.Length+32&&Guid.TryParseExact(args[1][Prefix.Length..],"N",out _)&&int.TryParse(args[2],out var pid)&&pid>0&&long.TryParse(args[3],out var time)&&time>0;
    internal static async Task<DoctorFixReceipt> Start(DoctorFirewallPlan plan, Func<ProcessStartInfo,Process?>? launch = null)
    {
        if(!OperatingSystem.IsWindows())throw new PlatformNotSupportedException();
        DoctorFirewall.ValidatePlan(plan,DateTimeOffset.UtcNow);
        using var parent=Process.GetCurrentProcess();var name=Prefix+Guid.NewGuid().ToString("N");
        using var pipe=new NamedPipeServerStream(name,PipeDirection.InOut,1,PipeTransmissionMode.Byte,PipeOptions.Asynchronous|PipeOptions.CurrentUserOnly);
        var start=new ProcessStartInfo(Environment.ProcessPath!){UseShellExecute=true,Verb="runas",WindowStyle=ProcessWindowStyle.Hidden};
        foreach(var arg in new[]{"--doctor-fix",name,parent.Id.ToString(),parent.StartTime.ToUniversalTime().ToFileTimeUtc().ToString()})start.ArgumentList.Add(arg);
        try {
            using var child=(launch??Process.Start)(start)??throw new IOException();using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(55));
            await pipe.WaitForConnectionAsync(timeout.Token);
            if(!GetNamedPipeClientProcessId(pipe.SafePipeHandle,out var peer)||peer!=child.Id||!SameUser(child)||child.SessionId!=parent.SessionId||
                !string.Equals(child.MainModule?.FileName,Environment.ProcessPath,StringComparison.OrdinalIgnoreCase))throw new InvalidDataException("修复辅助进程身份不匹配。");
            using var writer=new StreamWriter(pipe,new UTF8Encoding(false),4096,true){AutoFlush=true};
            await writer.WriteLineAsync(JsonSerializer.Serialize(plan,DoctorJson.Default.DoctorFirewallPlan));
            return JsonSerializer.Deserialize(await ReadLine(pipe,8192,timeout.Token),DoctorJson.Default.DoctorFixReceipt)??throw new InvalidDataException();
        }catch(Win32Exception e) when(e.NativeErrorCode==1223){return new("firewall",false,"已取消管理员授权。",DateTimeOffset.UtcNow.ToString("O"));}
    }
    // Byte-bounded IPC prevents ReadLineAsync from allocating an unbounded string.
    private static async Task<byte[]> ReadLine(Stream stream,int limit,CancellationToken token)
    {
        using var result=new MemoryStream();var b=new byte[1];
        while(await stream.ReadAsync(b,token)==1){if(b[0]==10)return result.ToArray();if(result.Length>=limit)throw new InvalidDataException();result.WriteByte(b[0]);}
        throw new EndOfStreamException();
    }
    public static async Task<int> Run(string[] args,PlayerProfile trusted)
    {
        if(!OperatingSystem.IsWindows()||!ValidArguments(args))return 2;
        try {
            using var parent=Process.GetProcessById(int.Parse(args[2]));using var self=Process.GetCurrentProcess();
            bool ParentMatches()=>!parent.HasExited&&parent.StartTime.ToUniversalTime().ToFileTimeUtc()==long.Parse(args[3])&&parent.SessionId==self.SessionId&&SameUser(parent)&&
                string.Equals(parent.MainModule?.FileName,Environment.ProcessPath,StringComparison.OrdinalIgnoreCase);
            if(!ParentMatches())return 3;
            using var pipe=new NamedPipeClientStream(".",args[1],PipeDirection.InOut,PipeOptions.Asynchronous,TokenImpersonationLevel.Anonymous);
            using var lifetime=new CancellationTokenSource(TimeSpan.FromSeconds(50));await pipe.ConnectAsync(lifetime.Token);
            if(!GetNamedPipeServerProcessId(pipe.SafePipeHandle,out var server)||server!=parent.Id)return 4;
            var plan=JsonSerializer.Deserialize(await ReadLine(pipe,16384,lifetime.Token),DoctorJson.Default.DoctorFirewallPlan)??throw new InvalidDataException();
            DoctorFirewall.ValidatePlan(plan,DateTimeOffset.UtcNow);if(!ParentMatches())return 3;
            var disconnected=Task.Run(async()=>{try{await ReadLine(pipe,1,lifetime.Token);}catch(Exception){}finally{lifetime.Cancel();}});
            using var writer=new StreamWriter(pipe,new UTF8Encoding(false),4096,true){AutoFlush=true};
            DoctorFixReceipt result;
            try {
                var directory=DoctorFirewall.ReceiptDirectory();
                SafeFiles.NoLinks(Path.Combine(directory,"execution.lock"));
                using var gate=new FileStream(Path.Combine(directory,"execution.lock"),FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);
                var consumed=Path.Combine(directory,plan.PlanId+".used");SafeFiles.NoLinks(consumed);
                using(var once=new FileStream(consumed,FileMode.CreateNew,FileAccess.Write,FileShare.None)){once.WriteByte(1);once.Flush(true);}
                var user=WindowsIdentity.GetCurrent().User?.Value??throw new InvalidDataException();
                var file=Path.Combine(directory,user+"-"+Trust.Digest(Encoding.UTF8.GetBytes(plan.CanonicalExePath.ToLowerInvariant()))+".json");SafeFiles.NoLinks(file);
                DoctorFirewallReceipt? prior=null;
                if(File.Exists(file)){
                    using var source=new FileStream(file,FileMode.Open,FileAccess.Read,FileShare.Read);
                    if(OperatingSystem.IsWindows())DoctorFirewall.ValidateReceiptFile(file);
                    if(source.Length>256*1024)throw new InvalidDataException();
                    prior=JsonSerializer.Deserialize(source,DoctorJson.Default.DoctorFirewallReceipt);
                }
                await DoctorFirewall.Execute(plan,trusted,new DoctorFirewall(),prior,r=>{
                    SafeFiles.Atomic(file,JsonSerializer.SerializeToUtf8Bytes(r,DoctorJson.Default.DoctorFirewallReceipt));
                    if(OperatingSystem.IsWindows())DoctorFirewall.ValidateReceiptFile(file);
                },lifetime.Token);
                result=new("firewall",true,plan.Action==DoctorFirewallAction.EnsureDnfAllowRules?"客户端专用放行规则已保存。":"已撤销指纹未变化的自建规则。",DateTimeOffset.UtcNow.ToString("O"));
            }catch(Exception e){result=new("firewall",false,LauncherEngine.FormatUserError(e),DateTimeOffset.UtcNow.ToString("O"));}
            await writer.WriteLineAsync(JsonSerializer.Serialize(result,DoctorJson.Default.DoctorFixReceipt));lifetime.Cancel();await disconnected;return result.Succeeded?0:1;
        }catch(Exception){return 1;}
    }
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    internal static bool SameUser(Process process)
    {
        if(!OpenProcessToken(process.Handle,8,out var token))return false;
        using(token)using(var remote=new WindowsIdentity(token.DangerousGetHandle()))using(var self=WindowsIdentity.GetCurrent())return self.User is not null&&self.User==remote.User;
    }
    [DllImport("kernel32.dll")]private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe,out int pid);
    [DllImport("kernel32.dll")]private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe,out int pid);
    [DllImport("advapi32.dll",SetLastError=true)]private static extern bool OpenProcessToken(nint process,uint access,out SafeAccessTokenHandle token);
}
