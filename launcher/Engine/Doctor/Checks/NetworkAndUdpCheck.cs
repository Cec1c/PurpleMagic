using System.Net.NetworkInformation;
using Microsoft.Win32;
using ServerS5A3;

namespace Dnf90.Launcher.Doctor.Checks;
internal static class NetworkAndUdpCheck
{
    internal static DoctorCheck[] Create(DoctorContext c) => [new("08_https","本机时间与官网 HTTPS",t=>Https(c,t)),new("09_channel","游戏频道 TCP 入口",t=>Channel(c,t)),
        new("10_network","网卡 / VPN / 代理",_=>Task.FromResult(Adapters())),new("11_udp","UDP 连通与出口比对",t=>DoctorUdp.Check(c,t))];
    internal static async Task<DoctorCard> Https(DoctorContext c,CancellationToken token,HttpClient? transport=null)
    {
        if (c.Profile.IsLocalDirect) return DoctorText.Skip("08_https","本机时间与官网 HTTPS","本机直连模式未配置远端更新源，无需检查官网 HTTPS。");
        try {
            using var api=new PlayerApi(c.Profile);
            using var response=await (transport??api.Http).GetAsync(c.Profile.ApiUrl.TrimEnd('/')+"/api/status",System.Net.Http.HttpCompletionOption.ResponseHeadersRead,token);
            if(!response.IsSuccessStatusCode) return DoctorText.Card("08_https","本机时间与官网 HTTPS","error","官网状态接口返回错误，请检查网络或联系管理员。");
            var date=response.Headers.Date;
            if(date is null) return DoctorText.Skip("08_https","本机时间与官网 HTTPS","HTTPS 证书校验通过，服务端未返回时间，未检查时钟差。");
            var skew=Math.Abs((DateTimeOffset.UtcNow-date.Value).TotalMinutes);
            return DoctorText.Card("08_https","本机时间与官网 HTTPS",skew>5?"error":"passed",skew>5?"本机与服务端时间相差超过五分钟，请校准 Windows 时间。":"HTTPS 证书和服务端时间检查通过。");
        } catch(OperationCanceledException) { throw; }
        catch(Exception) { return DoctorText.Card("08_https","本机时间与官网 HTTPS","error","DNS、HTTPS 或证书校验失败，请检查网络与系统时间。"); }
    }
    internal static async Task<DoctorCard> Channel(DoctorContext c,CancellationToken token)
    {
        try { var result=await ChannelProbe.Check(c.Profile,cancellation:token); return DoctorText.Card("09_channel","游戏频道 TCP 入口","passed",result.Message); }
        catch(InvalidOperationException error) { token.ThrowIfCancellationRequested(); return DoctorText.Card("09_channel","游戏频道 TCP 入口","error",error.Message); }
    }
    internal static DoctorCard Adapters()
    {
        if(!OperatingSystem.IsWindows()) return DoctorText.Skip("10_network","网卡 / VPN / 代理");
        var active=NetworkInterface.GetAllNetworkInterfaces().Where(x=>x.OperationalStatus==OperationalStatus.Up&&x.NetworkInterfaceType!=NetworkInterfaceType.Loopback).ToArray();
        using var settings=Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Internet Settings");
        var proxy=settings?.GetValue("ProxyEnable") is int n&&n!=0||settings?.GetValue("AutoConfigURL") is string {Length:>0};
        var risk=proxy||active.Length>1||active.Any(x=>new[]{"tun","tap","vpn","加速"}.Any(k=>(x.Name+" "+x.Description).Contains(k,StringComparison.OrdinalIgnoreCase)));
        return DoctorText.Card("10_network","网卡 / VPN / 代理",risk?"warning":"passed",risk?"发现代理、虚拟网卡或多网卡。活动网卡："+string.Join("、",active.Take(4).Select(x=>x.Name))+"。请自行核对分流设置。":"未发现明显的多出口或代理配置。");
    }
}
