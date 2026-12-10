using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;
using ServerS5A3;
namespace Dnf90.Launcher.Doctor;
internal sealed class DoctorFileIdentity : IDisposable
{
    private readonly FileStream file;
    internal string Hash { get; }
    internal DoctorFileIdentity(string path,PlayerProfile profile)
    {
        if(!OperatingSystem.IsWindows())throw new PlatformNotSupportedException();
        path=Path.GetFullPath(path);SafeFiles.NoLinks(path);
        if(!Path.GetFileName(path).Equals(profile.ClientSpec.ExecutableName,StringComparison.OrdinalIgnoreCase))throw new InvalidDataException("修复目标与客户端类型不符。");
        file=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read);
        try {
            var final=new StringBuilder(32768);var n=GetFinalPathNameByHandle(file.SafeFileHandle,final,(uint)final.Capacity,0);
            if(n==0||n>=final.Capacity||!final.ToString().Replace(@"\\?\","").Equals(path,StringComparison.OrdinalIgnoreCase))throw new InvalidDataException("客户端真实路径已变化。");
            SafeFiles.NoLinks(path);
            Hash=Convert.ToHexString(SHA256.HashData(file)).ToLowerInvariant();
            if(!Hash.Equals(profile.ExeSha256,StringComparison.OrdinalIgnoreCase)&&(profile.ClientSpec.IsS5A9||!NativeGuildCompatibility.AcceptsDerivative(profile,Hash)))throw new InvalidDataException("客户端与签名批准版本不符，未更改防火墙。");
        }catch{file.Dispose();throw;}
    }
    public void Dispose()=>file.Dispose();
    [DllImport("kernel32.dll",EntryPoint="GetFinalPathNameByHandleW",CharSet=CharSet.Unicode,SetLastError=true)]
    private static extern uint GetFinalPathNameByHandle(SafeFileHandle file,StringBuilder path,uint length,uint flags);
}
