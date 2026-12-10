using System.Buffers.Binary;
using System.IO.Compression;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using ServerS5A3;

internal static class S5A9Checks
{
    internal static async Task Run(Action<bool,string> check, Action<Action,string> reject)
    {
        var spec = ClientProfileSpec.Resolve("s5a9");
        check(ClientProfileSpec.Resolve(null).ExecutableName == "DNF.exe" && ClientProfileSpec.Resolve("").Id == "s5a3", "legacy profile defaults unchanged");
        check(spec.ExecutableName == "ARAD.exe" && spec.ProcessName == "ARAD" && spec.ConfigSubdirectory == "DNF95", "95 fixed process and configuration identity");
        foreach (var bad in new[]{"S5A9","unknown","../s5a9"," s5a9"}) reject(()=>ClientProfileSpec.Resolve(bad), "unknown profile rejected");
        var args = ClientProfileSpec.NativeArguments("Example_95", "password", "192.0.2.1", 23100);
        check(args == "99?192.0.2.1?23100?example_95?5f4dcc3b5aa765d61d8327deb882cf99?1?0?0?0?0?0?2?0?0?0?0", "95 native argument slots and lowercase MD5");
        foreach (var bad in new[]{"a?b","a b","汉字",new string('a',31),"a\n"}) reject(()=>ClientProfileSpec.NativeArguments(bad,"secret","127.0.0.1",23100), "95 account cannot inject arguments");
        reject(()=>ClientProfileSpec.NativeArguments("a","x","::1",23100), "95 IPv4 contract enforced");
        var packet = DirectoryBody(300, [15300,23101,65535]);
        check(ChannelProbe.DirectoryPorts(packet,"127.0.0.1",300,null,spec).SequenceEqual(new[]{15300,23101,65535}), "95 64-byte directory dynamic ports");
        reject(()=>ChannelProbe.DirectoryPorts(packet,"127.0.0.1"), "90 parser rejects 95 directory");
        reject(()=>ChannelProbe.DirectoryPorts(packet[..^16],"127.0.0.1",300,null,spec), "truncated 95 directory rejected");
        reject(()=>ChannelProbe.DirectoryPorts(packet,"192.0.2.1",300,null,spec), "95 host redirection rejected");
        reject(()=>ChannelProbe.DirectoryPorts(DirectoryBody(300,[22]),"127.0.0.1",300,null,spec), "95 probe excludes privileged ports");
        reject(()=>ChannelProbe.DirectoryPorts(packet,"127.0.0.1",301,null,spec), "95 directory identity still pinned");
        var profile = new PlayerProfile("https://localhost", new('a',64), "", "", "127.0.0.1",23100,new('b',64),new('c',64),"") { ServerProfile="s5a9" };
        profile.ValidateClientProfile();
        var local = profile with { ApiUrl="", CertificateSha256="", UpdatePublicKey="", ChannelServerId=2 };
        local.ValidateClientProfile();
        check(local.IsLocalDirect && !profile.IsLocalDirect, "95 local direct requires absent update origin");
        foreach (var bad in new[]{ local with { GameHost="192.0.2.1" }, local with { GameHost="127.0.0.2" },
            local with { GameHost="localhost" }, local with { ServerProfile="s5a3" },
            local with { RegistrationUrl="https://localhost/api/register" } })
            reject(bad.ValidateClientProfile, "only 95 exact loopback without registration may omit update origin");
        reject(()=> (profile with { RegistrationUrl="http://localhost/api/register" }).ValidateClientProfile(), "95 registration requires TLS");
        reject(()=> (profile with { RegistrationUrl="https://localhost/api/register?password=x" }).ValidateClientProfile(), "95 registration URL forbids query credentials");
        reject(()=> (profile with { ChannelHistory=new(936,"eA==") }).ValidateClientProfile(), "95 rejects 90 history strategy");
        reject(()=> (profile with { EnableQQBinding=true }).ValidateClientProfile(), "95 rejects ticket account policies");
        await Probe(profile,check);
        await Probe(local,check);
        await Registration(profile,check);
    }

    private static byte[] DirectoryBody(int server, int[] ports)
    {
        var data = new byte[(12+ports.Length*64+15)/16*16];
        BinaryPrimitives.WriteInt32LittleEndian(data,1);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(4),server);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(8),ports.Length);
        for (var i=0;i<ports.Length;i++) {
            Encoding.ASCII.GetBytes("127.0.0.1").CopyTo(data,12+i*64+28);
            BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(12+i*64+60),ports[i]);
        }
        return data;
    }
    private static async Task Probe(PlayerProfile profile, Action<bool,string> check)
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var bootstrap = new TcpListener(IPAddress.Loopback,0); bootstrap.Start();
        using var game = new TcpListener(IPAddress.Loopback,0); game.Start();
        var key = "EMU-LAB-KEY-0001"u8.ToArray();
        byte[] Encode(byte[] raw) {
            var padded = new byte[(raw.Length+15)/16*16]; raw.CopyTo(padded,0);
            using var aes=Aes.Create();aes.Key=key;
            using var output=new MemoryStream();
            using(var z=new ZLibStream(output,CompressionLevel.Fastest,true)) z.Write(aes.EncryptEcb(padded,PaddingMode.None));
            return output.ToArray();
        }
        async Task Send(NetworkStream stream, byte op, byte[] body) {
            var frame=ChannelProbe.Request(op,11+body.Length);body.CopyTo(frame,11);await stream.WriteAsync(frame,cancel.Token);
        }
        var server=Task.Run(async()=>{
            using var connection=await bootstrap.AcceptTcpClientAsync(cancel.Token);var stream=connection.GetStream();
            await ChannelProbe.ReadPacket(stream,0x0b,cancel.Token);
            var ack=new byte[36];key.CopyTo(ack,4);await Send(stream,0x0c,ack);
            await ChannelProbe.ReadPacket(stream,0x09,cancel.Token);await Send(stream,0x0a,Encode("[server]"u8.ToArray()));
            await ChannelProbe.ReadPacket(stream,0x11,cancel.Token);await Send(stream,0x12,Encode(DirectoryBody(300,[((IPEndPoint)game.LocalEndpoint).Port])));
            using var accepted=await game.AcceptTcpClientAsync(cancel.Token);
        });
        var result=await ChannelProbe.Check(profile with { BootstrapPort=((IPEndPoint)bootstrap.LocalEndpoint).Port,ChannelServerId=300 },cancellation:cancel.Token);
        await server; check(result.Channels==1&&result.TestedPorts==1&&result.ChannelIds.Length==0,"95 full bootstrap exchange and game probe on loopback");
    }
    private static async Task Registration(PlayerProfile profile, Action<bool,string> check)
    {
        using var key=RSA.Create(2048);
        var request=new CertificateRequest("CN=localhost",key,HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1);
        var san=new SubjectAlternativeNameBuilder();san.AddDnsName("localhost");request.CertificateExtensions.Add(san.Build());
        using var ephemeral=request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1),DateTimeOffset.UtcNow.AddHours(1));
        using var cert=new X509Certificate2(ephemeral.Export(X509ContentType.Pfx));
        foreach(var status in new[]{201,409,400,429,302}) {
            using var cancel=new CancellationTokenSource(TimeSpan.FromSeconds(10));
            using var server=new TcpListener(IPAddress.Loopback,0);server.Start();
            var url=$"https://localhost:{((IPEndPoint)server.LocalEndpoint).Port}/api/register";
            var served=Task.Run(async()=>{
                using var socket=await server.AcceptTcpClientAsync(cancel.Token);using var tls=new SslStream(socket.GetStream());
                await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate=cert },cancel.Token);
                using var reader=new StreamReader(tls,Encoding.UTF8,false,1024,true);
                var first=await reader.ReadLineAsync(cancel.Token);var length=0;string? line;
                while(!string.IsNullOrEmpty(line=await reader.ReadLineAsync(cancel.Token))) if(line.StartsWith("Content-Length:",StringComparison.OrdinalIgnoreCase)) length=int.Parse(line[15..]);
                var raw=new char[length];var read=await reader.ReadBlockAsync(raw.AsMemory(),cancel.Token);
                if(read!=length)throw new EndOfStreamException();
                using var json=JsonDocument.Parse(new string(raw));
                var valid=first=="POST /api/register HTTP/1.1"&&json.RootElement.GetProperty("account").GetString()=="example_95"&&json.RootElement.GetProperty("password").GetString()=="password";
                var body=status==201?"{\"ok\":true}":"{\"message\":\"password=private-fixture-value\"}";
                var response=$"HTTP/1.1 {status} Result\r\nContent-Length: {Encoding.UTF8.GetByteCount(body)}\r\nConnection: close\r\nLocation: https://example.invalid/secret\r\n\r\n{body}";
                await tls.WriteAsync(Encoding.UTF8.GetBytes(response),cancel.Token);return valid;
            });
            var passed=false;
            try { await NativeRegistration.Register(profile with { RegistrationUrl=url, RegistrationCertificateSha256=Convert.ToHexString(SHA256.HashData(cert.RawData)) },"Example_95","password");passed=status==201; }
            catch(InvalidOperationException e) { passed=status!=201&&!e.Message.Contains("private-fixture-value"); }
            check(await served&&passed,"95 HTTPS registration status and credential-safe response "+status);
        }
    }
}
