using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Diagnostics;
using ServerS5A3;

namespace Dnf90.Launcher.Doctor;

// Credentials are used only in memory and are never members of DoctorReport.
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record DoctorUdpGrant(int version,bool enabled,string? grant_id=null,string? mac_key=null,int probe_port=0,
    string? expires_utc=null,string? comparison_scope=null,ulong connection_generation=0,string? disabled_reason=null);
internal sealed record DoctorUdpRequest(string read_token,string correlation_id);

internal static class DoctorUdp
{
    internal static DoctorUdpGrant Decode(byte[] raw,DateTimeOffset now)
    {
        if(raw.Length>16384)throw new InvalidDataException();
        var g=JsonSerializer.Deserialize(raw,DoctorJson.Default.DoctorUdpGrant)??throw new InvalidDataException();
        if(g.version!=1)throw new InvalidDataException();
        if(!g.enabled)return g;
        if(!Regex.IsMatch(g.grant_id??"",@"\A[0-9a-f]{16}\z")||!Regex.IsMatch(g.mac_key??"",@"\A[0-9a-f]{32}\z")||
            g.probe_port is <1024 or >65535||!DateTimeOffset.TryParse(g.expires_utc,out var expires)||expires<=now||expires>now.AddSeconds(35)||
            !string.IsNullOrEmpty(g.disabled_reason)||g.comparison_scope is not ("http_egress_only" or "game_tcp_session")||
            (g.comparison_scope=="http_egress_only")!=(g.connection_generation==0))throw new InvalidDataException();
        return g;
    }
    internal static byte[] Request(DoctorUdpGrant g,byte seq,byte[] nonce)
    {
        if(seq>2||nonce.Length!=8)throw new InvalidDataException();
        var b=new byte[32];"PMU1"u8.CopyTo(b);b[4]=1;b[5]=seq;
        Convert.FromHexString(g.grant_id!).CopyTo(b,8);nonce.CopyTo(b,16);
        HMACSHA256.HashData(Convert.FromHexString(g.mac_key!).AsSpan(),[.."PMU1-REQ"u8,..b.AsSpan(0,24)]).AsSpan(0,8).CopyTo(b.AsSpan(24));return b;
    }
    internal static bool Accept(DoctorUdpGrant g,ReadOnlySpan<byte> b,byte[][] nonces,int sentMask,ref int acknowledged,out byte flags)
    {
        flags=0;
        if(b.Length!=32||!b[..4].SequenceEqual("PMU1"u8)||b[4]!=1||b[5]>2||(sentMask&(1<<b[5]))==0||(acknowledged&(1<<b[5]))!=0||
            (b[6]&0xe0)!=0||b[7]!=0||!b.Slice(8,8).SequenceEqual(nonces[b[5]]))return false;
        var expected=HMACSHA256.HashData(Convert.FromHexString(g.mac_key!).AsSpan(),[.."PMU1-RSP"u8,..Convert.FromHexString(g.grant_id!),..b[..16]]);
        if(!CryptographicOperations.FixedTimeEquals(expected.AsSpan(0,16),b[16..]))return false;
        if((b[6]&2)!=0&&(b[6]&1)==0||(b[6]&8)!=0&&(b[6]&4)==0)return false;
        acknowledged|=1<<b[5];flags=b[6];return true;
    }
    internal static async Task<DoctorCard> Check(DoctorContext c,CancellationToken token,HttpClient? transport=null)
    {
        const string id="11_udp",title="UDP 连通与出口比对";
        using var api=new PlayerApi(c.Profile);
        var grant=c.NetcheckGrant;
        using var request=new HttpRequestMessage(HttpMethod.Post,c.Profile.ApiUrl.TrimEnd('/')+"/api/diagnostics/netcheck") {
            Content=JsonContent.Create(new DoctorUdpRequest(grant?.Read_token??"",grant?.Correlation_id??""),DoctorJson.Default.DoctorUdpRequest)};
        using var response=await (transport??api.Http).SendAsync(request,System.Net.Http.HttpCompletionOption.ResponseHeadersRead,token);
        if(response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.NotImplemented)return DoctorText.Card(id,title,"info","当前服务端未启用 UDP 探针（正常现象，不影响游玩）。");
        if(response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable)return DoctorText.Skip(id,title,"服务端探针繁忙，已跳过。");
        response.EnsureSuccessStatusCode();
        await using var stream=await response.Content.ReadAsStreamAsync(token);using var body=new MemoryStream();
        var buffer=new byte[2048];int n;while((n=await stream.ReadAsync(buffer,token))>0){if(body.Length+n>16384)throw new InvalidDataException();body.Write(buffer,0,n);}
        var g=Decode(body.ToArray(),DateTimeOffset.UtcNow);
        if(!g.enabled)return DoctorText.Card(id,title,"info","当前服务端未启用 UDP 探针（正常现象，不影响游玩）。");
        // Signed profile is the sole destination authority. No endpoint field is accepted in Grant JSON.
        if(!IPAddress.TryParse(c.Profile.GameHost,out var host))throw new InvalidDataException();
        return await Probe(g,host,token);
    }
    internal static async Task<DoctorCard> Probe(DoctorUdpGrant g,IPAddress host,CancellationToken token)
    {
        const string id="11_udp",title="UDP 连通与出口比对";
        using var udp=new UdpClient(host.AddressFamily);udp.Connect(host,g.probe_port);
        using var lifetime=CancellationTokenSource.CreateLinkedTokenSource(token);lifetime.CancelAfter(1600);
        var nonces=Enumerable.Range(0,3).Select(_=>RandomNumberGenerator.GetBytes(8)).ToArray();
        var confirmed=0;var sent=0;var sentMask=0;var flags=new List<byte>();
        var sender=Task.Run(async()=>{for(byte seq=0;seq<3;seq++){if(seq>0)await Task.Delay(500,lifetime.Token);Interlocked.Or(ref sentMask,1<<seq);await udp.SendAsync(Request(g,seq,nonces[seq]),lifetime.Token);Interlocked.Increment(ref sent);}},lifetime.Token);
        try {while(confirmed!=7){var packet=await udp.ReceiveAsync(lifetime.Token);if(packet.RemoteEndPoint.Address.Equals(host)&&packet.RemoteEndPoint.Port==g.probe_port&&Accept(g,packet.Buffer,nonces,Volatile.Read(ref sentMask),ref confirmed,out var bits))flags.Add(bits);}}
        catch(OperationCanceledException){}
        finally {lifetime.Cancel();try{await sender;}catch(OperationCanceledException){}}
        if(token.IsCancellationRequested||sent<3)return DoctorText.Skip(id,title,"本次体检预算耗尽，未完成三个探针包，已跳过。");
        if(flags.Count==0)return DoctorText.Card(id,title,"error","三个 UDP 探针均未收到有效认证响应，请检查分流或防火墙。");
        var game=g.comparison_scope=="game_tcp_session"&&flags.All(x=>(x&4)!=0);
        var http=flags.All(x=>(x&1)!=0);
        var mismatch=flags.Any(x=>(x&1)!=0&&(x&2)==0||game&&(x&4)!=0&&(x&8)==0);
        var message=$"UDP 认证响应 {flags.Count}/3。"+(game?"已比对局内游戏 TCP/UDP 出口。":http?"仅完成登录前 HTTP/UDP 比对；局内同源性未检查，请进入游戏后复核。":"服务端未完成出口比对，局内同源性未检查。")+
            (mismatch?" 检测到出口不一致。":"")+(flags.Any(x=>(x&16)!=0)?" 已验证至游戏服链路，独立远端中继实态以局内上下文为准。":"");
        return DoctorText.Card(id,title,mismatch?"error":flags.Count<3||!game&&!http?"warning":"passed",message);
    }
}
