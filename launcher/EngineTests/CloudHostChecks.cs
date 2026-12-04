using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Dnf90.Launcher;
using ServerS5A3;

internal static class CloudHostChecks
{
    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> send) : HttpMessageHandler
    { protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel) => Task.FromResult(send(request)); }

    internal static async Task Run(string temp, Action<bool, string> check)
    {
        void Reject(Action action) { try { action(); } catch (InvalidDataException) { check(true, "invalid cloud host rejected"); return; } throw new Exception("unsafe cloud host accepted"); }
        foreach (var bad in new[] { "", "*", "*.*", "*.cn", "*.com", "*.com.cn", "*.co.uk", "*.or.jp", "*.*.mini189.cn", "a*.mini189.cn", "foo.*.mini189.cn", "127.0.0.1", "2130706433", "a.123", "[::1]", "localhost", "a.localhost", "a.local", "a.internal", "a.lan", "a.arpa", "a.invalid", "example.com.", "a..com", "-bad.com", "bad-.com", "example.com:443", "https://example.com", " example.com", "example.com ", "example.com\n", "K.example.com", new string('a',64)+".com" }) Reject(() => CloudHostPolicy.Validate([bad]));
        Reject(() => CloudHostPolicy.Validate(Enumerable.Repeat("example.com",33).ToArray()));
        check(CloudHostPolicy.Validate(["CDN.EXAMPLE.COM", "cdn.example.com", "*.mini189.cn"]).SequenceEqual(new[] {"*.mini189.cn", "cdn.example.com"}), "cloud host normalization and deduplication");
        check(CloudHostPolicy.IsAllowed("a.b.mini189.cn", []) && !CloudHostPolicy.IsAllowed("mini189.cn", []) && !CloudHostPolicy.IsAllowed("a.mini189.cn.evil.com", []), "multi-label wildcard excludes apex and suffix spoofs");
        foreach (var raw in new[] {"{}", "{\"AllowedCloudDownloadHosts\":null}"}) check(JsonSerializer.Deserialize(raw,CoreJson.Default.PlayerProfile)!.AllowedCloudDownloadHosts.Length==0, "missing/null cloud hosts stay compatible");

        using var key = RSA.Create(2048);
        var root = new PlayerProfile("https://origin.example.test",new('a',64),key.ExportSubjectPublicKeyInfoPem(),"","192.0.2.1",7001,new('b',64),new('c',64),"") { DownloadTransportPolicy="cloud-only" };
        var doc = new Bootstrap("DNF90-Flutter",1,4,root with {AllowedCloudDownloadHosts=["*.future.example.com", "origin.example.test"]},[],null,null);
        byte[] Sign(Bootstrap b) { var raw=JsonSerializer.SerializeToUtf8Bytes(b,WireJson.Default.Bootstrap); return JsonSerializer.SerializeToUtf8Bytes(new SignedEnvelope(Convert.ToBase64String(raw),Convert.ToBase64String(key.SignData(raw,HashAlgorithmName.SHA256,RSASignaturePadding.Pss))),CoreJson.Default.SignedEnvelope); }
        var signed = Trust.Verify(Sign(doc),root);
        Reject(() => Trust.Verify(Sign(doc with {Profile=root with {AllowedCloudDownloadHosts=["*.cn"]}}),root));
        var envelope=JsonSerializer.Deserialize(Sign(doc),CoreJson.Default.SignedEnvelope)!;
        var tampered=JsonSerializer.SerializeToUtf8Bytes(envelope with {Payload=Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(doc with {Sequence=5},WireJson.Default.Bootstrap))},CoreJson.Default.SignedEnvelope);
        Reject(() => Trust.Verify(tampered,root));
        Reject(() => { using var engine=new LauncherEngine(root with {AllowedCloudDownloadHosts=["*"]},Path.Combine(temp,"invalid-cloud-host")); });
        var extra=root.EffectiveCloudDownloadHosts(signed.Profile);
        byte[] data="PK-cloud-fixture"u8.ToArray(); var hash=Trust.Digest(data);
        var release=new BundleRelease("1.2.0",root.ApiUrl+LauncherBuild.ChannelPath+"bundles/"+hash+".zip",data.Length,hash);
        foreach (var target in new[] {"https://cloudcube.wuxi.cn/f", "https://a.b.mini189.cn/f", "https://cdn.future.example.com/f", "https://cdn.baidupcs.com/f"}) {
            var calls=0;
            using var client=new LauncherBundleDownloader(root,new Handler(r=>{
                if (++calls==1) {check(r.Headers.GetValues(LauncherBundleDownloader.CloudCapabilityHeader).Single()=="tianyi-v2","new protocol on origin request"); var response=new HttpResponseMessage(HttpStatusCode.TemporaryRedirect);response.Headers.Location=new(target);return response;}
                check(r.Headers.UserAgent.ToString()==(target.Contains("baidupcs.com")?"pan.baidu.com":"PurpleMagic") && !r.Headers.Contains(LauncherBundleDownloader.CloudCapabilityHeader),"provider-specific UA without origin negotiation headers");
                return new(HttpStatusCode.OK){Content=new ByteArrayContent(data)};
            }),extraCloudHosts:extra);
            var cache=Path.Combine(temp,"cloud-"+Guid.NewGuid().ToString("N"));
            check(File.ReadAllBytes(await client.Download(release,cache,null,default)).SequenceEqual(data),"signed dynamic or builtin APP download succeeds");
        }
        foreach (var target in new[] {"https://a.mini189.cn:/f", "https://a.mini189.cn/f#", "https://a.mini189.cn/f x", "https://origin.example.test/back", "https://mini189.cn/f", "https://a.mini189.cn.evil.com/f", "https://unsigned.example.com/f", "http://a.mini189.cn/f", "https://u@a.mini189.cn/f", "https://a.mini189.cn:444/f", "https://a.mini189.cn./f", "https://a.mini189.cn/f#x", "https://127.0.0.1/f"}) {
            var calls=0;
            using var client=new LauncherBundleDownloader(root,new Handler(_=>{calls++;var r=new HttpResponseMessage(HttpStatusCode.TemporaryRedirect);r.Headers.Location=new(target);return r;}),extraCloudHosts:extra);
            try {await client.Download(release,Path.Combine(temp,"denied-"+Guid.NewGuid().ToString("N")),null,default);throw new Exception("unsafe redirect followed");}
            catch(InvalidDataException){check(calls==1,"unsafe/self-loop cloud redirect rejected before provider request");}
        }
        // The same verified host union must also govern /blobs, with full hash verification.
        var file=new ContentFile("DNF.exe",data.Length,hash,true,"none","",0);
        var content=new ContentRelease("1","fixture","stable",1,new('d',64),root.ApiUrl,root.CertificateSha256,[file]);
        using var downloader=new LauncherBundleDownloader(root,new Handler(r=>{
            if(r.RequestUri!.Host=="origin.example.test"){var response=new HttpResponseMessage(HttpStatusCode.TemporaryRedirect);response.Headers.Location=new("https://cdn.future.example.com/blob");return response;}
            return new(HttpStatusCode.OK){Content=new ByteArrayContent(data)};
        }),extraCloudHosts:extra);
        var partial=Path.Combine(temp,"cloud-content.part");await downloader.DownloadContent(content,file,partial,null,default);
        check(File.ReadAllBytes(partial).SequenceEqual(data),"signed dynamic host downloads game content");
    }
}
