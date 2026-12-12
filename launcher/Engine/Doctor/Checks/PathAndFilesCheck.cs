using System.Text;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Dnf90.Launcher.Doctor.Checks;
internal static class PathAndFilesCheck
{
    internal static DoctorCheck[] Create(DoctorContext c) => [new("01_path","运行与客户端路径",_=> Task.FromResult(PathCheck(c))), new("02_files","核心文件完整性",t=>Task.FromResult(Files(c,t)))];
    internal static DoctorCard PathCheck(DoctorContext c)
    {
        const string id="01_path", title="运行与客户端路径";
        var resolution=ClientDirectoryDiscovery.Resolve(c.ClientDirectory, spec: c.Profile.ClientSpec);
        if (!resolution.IsValid) return DoctorText.Card(id,title,"error",ClientDirectoryDiscovery.DescribeInvalid(resolution)+" "+c.Paths.Warnings);
        try {
            SafeFiles.NoLinks(resolution.Path);
            foreach(var name in new[]{c.Profile.ClientSpec.ExecutableName,"Script.pvf"}) if(File.Exists(Path.Combine(resolution.Path,name))&&(File.GetAttributes(Path.Combine(resolution.Path,name))&FileAttributes.ReadOnly)!=0)throw new IOException();
            if(!OperatingSystem.IsWindows())return DoctorText.Skip(id,title,"当前系统不支持 Windows 目录权限检查。");
            // Open existing directory with FILE_ADD_FILE access. This checks the
            // effective ACL without creating a probe file in a read-only scan.
            using var permission=CreateFile(resolution.Path,2,7,0,3,0x02000000,0);
            if(permission.IsInvalid)throw new IOException();
        }
        catch (Exception) { return DoctorText.Card(id,title,"error","客户端目录无法写入或核心文件只读，请移至可写目录后重新选择。"); }
        var clientWarning=ClientDirectoryDiscovery.Warnings(resolution.Path);
        var warning=(clientWarning+" "+c.Paths.Warnings).Trim();
        var status=clientWarning.Length>0 || RootLocationGuard.IsOneDrive(c.Paths.LauncherRoot) ? "warning" :
            c.Paths.IsLegacyAppDataInstall ? "info" : warning.Length>0 ? "warning" : "passed";
        return DoctorText.Card(id,title,status,warning.Length>0?warning:"目录结构及写入权限正常。");
    }
    internal static DoctorCard Files(DoctorContext c,CancellationToken token)
    {
        const string id="02_files", title="核心文件完整性";
        try { c.Profile.ClientSpec.VerifyIsolation(c.ClientDirectory); }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException) { return DoctorText.Card(id,title,"error",error.Message,"repair_client"); }
        var cached=true;
        var reportPath=System.IO.Path.Combine(c.StateRoot,"content-check.txt"); SafeFiles.NoLinks(reportPath);
        var report=File.Exists(reportPath)&&new FileInfo(reportPath).Length<1024*1024?File.ReadAllText(reportPath,Encoding.UTF8):"";
        foreach(var name in new[]{c.Profile.ClientSpec.ExecutableName,"Script.pvf"}) {
            token.ThrowIfCancellationRequested();
            var path=SafeFiles.Target(c.ClientDirectory,name); var file=new FileInfo(path);
            var expected=c.Content?.Files.FirstOrDefault(x=>x.Path.Equals(name,StringComparison.OrdinalIgnoreCase));
            if(!file.Exists||file.Length==0||expected is not null&&file.Length!=expected.Length)
                return DoctorText.Card(id,title,"error",name+" 缺失、为空或大小与签名清单不符。","repair_client");
            // The legacy report has no captured file mtime: it is supporting history,
            // never proof of the current digest. Fast checks intentionally do no hash.
            cached &= expected is not null&&report.Contains(expected.Sha256,StringComparison.OrdinalIgnoreCase)&&file.LastWriteTimeUtc<=File.GetLastWriteTimeUtc(reportPath);
        }
        if(File.Exists(System.IO.Path.Combine(c.ClientDirectory,".dnf90-update","journal.json")))
            return DoctorText.Card(id,title,"warning","存在未完成更新事务，请先恢复。","clean_cache");
        return cached
            ? DoctorText.Card(id,title,"passed","核心文件大小正常，与上次签名校验记录一致；如需深度复核摘要可按需执行修复。","repair_client")
            : DoctorText.Card(id,title,"info","大小快速检查通过；尚无可复用的上次签名校验记录，可按需运行修复深度复核。","repair_client");
    }
    [DllImport("kernel32.dll",EntryPoint="CreateFileW",CharSet=CharSet.Unicode,SetLastError=true)]
    private static extern SafeFileHandle CreateFile(string path,uint access,uint share,nint security,uint creation,uint flags,nint template);
}
