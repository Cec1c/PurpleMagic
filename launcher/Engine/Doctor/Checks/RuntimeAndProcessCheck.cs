using System.Diagnostics;
using System.Text.Json;
using ServerS5A3;

namespace Dnf90.Launcher.Doctor.Checks;
internal static class RuntimeAndProcessCheck
{
    internal static DoctorCheck[] Create(DoctorContext c) => [new("05_runtime","32 位系统运行库",_=>Task.FromResult(Runtime())),
        new("06_process","残留进程与磁盘空间",_=>Task.FromResult(Processes(c))),new("07_config","本机游戏配置",_=>Task.FromResult(Configuration(c)))];
    internal static DoctorCard Runtime()
    {
        var system=Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var directory=Path.Combine(system,Environment.Is64BitOperatingSystem?"SysWOW64":"System32");
        var missing=new[]{"vcruntime140.dll","msvcp140.dll","d3dx9_43.dll","msvcr100.dll"}.Where(x=>!File.Exists(Path.Combine(directory,x))).ToArray();
        return DoctorText.Card("05_runtime","32 位系统运行库",missing.Any(x=>x!="msvcr100.dll")?"error":missing.Length>0?"warning":"passed",
            missing.Length>0?"缺少 "+string.Join("、",missing)+"，请按官方说明安装匹配的运行库。":"所需 32 位运行库文件存在。");
    }
    internal static DoctorProcess[] GameProcesses(string directory, ClientProfileSpec? spec = null)
    {
        if(string.IsNullOrWhiteSpace(directory)||!Path.IsPathFullyQualified(directory))throw new InvalidDataException("请先选择客户端目录。");
        var exe=Path.GetFullPath(Path.Combine(directory,(spec ?? ClientProfileSpec.Resolve(null)).ExecutableName)); var found=new List<DoctorProcess>();
        foreach(var p in Process.GetProcessesByName((spec ?? ClientProfileSpec.Resolve(null)).ProcessName)) using(p) {
            try { if(p.MainModule?.FileName is { } path&&Path.GetFullPath(path).Equals(exe,StringComparison.OrdinalIgnoreCase))
                found.Add(new(p.Id,p.StartTime.ToUniversalTime().ToFileTimeUtc(),path,p.Responding)); }
            catch (Exception) { throw new IOException("process_identity_unavailable"); }
        }
        return found.ToArray();
    }
    internal static DoctorCard Processes(DoctorContext c, string? installation = null)
    {
        var launcherDrive=new DriveInfo(Path.GetPathRoot(c.Paths.LauncherRoot)!);
        var clientDrive=new DriveInfo(Path.GetPathRoot(c.ClientDirectory)!);
        var launcherFree=launcherDrive.AvailableFreeSpace; var clientFree=clientDrive.AvailableFreeSpace;
        var free=Math.Min(launcherFree,clientFree);
        var count=GameProcesses(c.ClientDirectory,c.Profile.ClientSpec).Length;
        var install=installation??c.Paths.InstallRoot;
        var locks=new[]{Path.Combine(c.ClientDirectory,".dnf90-update","update.lock"),Path.Combine(install,".launcher-install.lock")};
        var locked=locks.Any(LockBusy);
        var pending=File.Exists(Path.Combine(c.ClientDirectory,".dnf90-update","journal.json"))||File.Exists(Path.Combine(install,".launcher-update.json"));
        var stages=0; var hash=Path.GetFileName(install);var parent=Path.GetDirectoryName(install)!;
        if(LauncherPaths.IsSlot(hash)&&c.Paths.PortableCacheRoot is { } cache&&string.Equals(parent,Path.TrimEndingDirectorySeparator(cache),StringComparison.OrdinalIgnoreCase)) {
            locked|=LockBusy(Path.Combine(parent,"."+hash+".prepare.lock"));
            stages=Directory.EnumerateDirectories(parent,hash+".stage-*",SearchOption.TopDirectoryOnly).Take(64).Count();
        }
        return DoctorText.Card("06_process","残留进程与磁盘空间",free<300L*1024*1024?"error":free<1024L*1024*1024||count>0||locked||pending||stages>0?"warning":"passed",
            $"登录器所在磁盘（{launcherDrive.Name}）剩余 {launcherFree/(1024*1024)} MiB；客户端所在磁盘（{clientDrive.Name}）剩余 {clientFree/(1024*1024)} MiB；匹配到 {count} 个游戏进程，{stages} 个待检查缓存。窗口无响应不代表可以强制结束。"+
            (locked?"更新锁被占用，请等待更新完成。":pending?"存在未完成更新事务，请先恢复。":""),locked?[]:pending?["clean_cache"]:["close_processes","clean_cache"]);
    }
    internal static bool LockBusy(string path)
    {
        SafeFiles.NoLinks(path);if(!File.Exists(path))return false;
        try { using var probe=new FileStream(path,FileMode.Open,FileAccess.ReadWrite,FileShare.None); return false; }
        catch(IOException error) when((error.HResult&0xffff) is 32 or 33) { return true; }
    }
    internal static DoctorCard Configuration(DoctorContext c)
    {
        var pref=Path.Combine(c.StateRoot,"preferences.json"); SafeFiles.NoLinks(pref);
        if(File.Exists(pref)) {
            if(new FileInfo(pref).Length>65536) return DoctorText.Card("07_config","本机游戏配置","error","登录器配置大小异常，请保留文件并联系管理员。");
            try { var settings=JsonSerializer.Deserialize(File.ReadAllBytes(pref),WireJson.Default.Preferences)??throw new JsonException(); if(settings.ClientDirectory is null||settings.Account is null)throw new JsonException(); }
            catch(JsonException) { return DoctorText.Card("07_config","本机游戏配置","error","登录器配置无法读取，请保留文件并联系管理员。"); }
        }
        var config=NativeChannelHistory.ConfigurationPath(c.Profile.ClientSpec); SafeFiles.NoLinks(config);
        var large=File.Exists(config)&&new FileInfo(config).Length>1024*1024;
        return DoctorText.Card("07_config","本机游戏配置",large?"warning":"passed",large?"DNF.cfg 大小异常，可备份后重置。":"配置文件可读取，未发现异常体积。","reset_config");
    }
}
