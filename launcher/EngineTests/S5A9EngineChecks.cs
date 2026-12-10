using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dnf90.Launcher;
using Dnf90.Launcher.Diagnostics;
using Dnf90.Launcher.Doctor;
using Dnf90.Launcher.Doctor.Checks;
using ServerS5A3;

internal static class S5A9EngineChecks
{
    internal static async Task Run(string temp, Action<bool,string> check)
    {
        void Reject(Action action,string name) { try { action(); } catch(Exception e) when(e is InvalidDataException or InvalidOperationException or IOException) { check(true,name); return; } throw new Exception(name); }
        using var key=RSA.Create(2048);
        var profile=new PlayerProfile("https://fixture.test",new('a',64),key.ExportSubjectPublicKeyInfoPem(),"","192.0.2.1",23100,new('b',64),new('c',64),"") { ServerProfile="s5a9" };
        var spec=profile.ClientSpec;
        var bundle=Path.Combine(temp,"s5a9-bundle");Directory.CreateDirectory(bundle);
        Reject(()=>BundleInstaller.RequireBuildFlavor(bundle,"standard",spec),"95 app update rejects missing profile marker");
        File.WriteAllText(Path.Combine(bundle,"build-flavor.json"),"{\"format\":1,\"flavor\":\"standard\",\"serverProfile\":\"s5a3\"}");
        Reject(()=>BundleInstaller.RequireBuildFlavor(bundle,"standard",spec),"95 app update rejects 90 package before app replacement");
        File.WriteAllText(Path.Combine(bundle,"build-flavor.json"),"{\"format\":1,\"flavor\":\"standard\",\"serverProfile\":\"s5a9\"}");
        BundleInstaller.RequireBuildFlavor(bundle,"standard",spec);
        Reject(()=>BundleInstaller.RequireBuildFlavor(bundle,"standard"),"90 app update rejects 95 package");
        ContentFile FileEntry(string name,string? hash=null)=>new(name,1,hash??new('e',64),true,"none","",0);
        var content=new ContentRelease("V1","fixture","stable",1,new('d',64),profile.ApiUrl,"",[FileEntry("ARAD.exe",profile.ExeSha256),FileEntry("Script.pvf",profile.PvfSha256)]);
        var release=new Bootstrap("DNF90-Flutter",1,1,profile,[],content,null);
        byte[] Sign(Bootstrap value) {
            var raw=JsonSerializer.SerializeToUtf8Bytes(value,WireJson.Default.Bootstrap);
            return JsonSerializer.SerializeToUtf8Bytes(new SignedEnvelope(Convert.ToBase64String(raw),Convert.ToBase64String(key.SignData(raw,HashAlgorithmName.SHA256,RSASignaturePadding.Pss))),CoreJson.Default.SignedEnvelope);
        }
        foreach(var path in new[]{"ARADbase.dll","D95Native.dll","95JP.dll","dstr.dat","DpsMeter.ini","dps/a.png","SoundPacks/a.npk","ImagePacks2/a.npk"})
            check(Trust.Verify(Sign(release with { Content=content with { Files=[..content.Files,FileEntry(path)] } }),profile).Content!.Files.Length==3,"95 signed content accepts "+path);
        foreach(var path in new[]{"DNF.exe","CombatPower.dll","DpsMeter.dll","other.dll","dps/a.exe","dps/a.png.exe","SoundPacks/a.dll","x/ARADbase.dll","../ARAD.exe","dps/../x.png","dps/CON.png","dps/a.png.","dps/a.png:stream"})
            Reject(()=>Trust.Verify(Sign(release with { Content=content with { Files=[..content.Files,FileEntry(path)] } }),profile),"95 signed content rejects "+path);
        Reject(()=>Trust.Verify(Sign(release with { Content=content with { Files=[FileEntry("DNF.exe",profile.ExeSha256),content.Files[1]] } }),profile),"95 requires paired ARAD and PVF");
        Reject(()=>Trust.Verify(Sign(release with { Profile=profile with { ServerProfile="s5a3" } }),profile),"signed metadata cannot change embedded client profile");
        Reject(()=>Trust.Verify(Sign(release with { Profile=profile with { RegistrationUrl="https://fixture.test/api/register" } }),profile),"signed metadata cannot redirect native registration credentials");
        var client=Path.Combine(temp,"s5a9-client");ClientDirectoryChecks.SeedClientStructure(client,false);
        File.WriteAllText(Path.Combine(client,"ARAD.exe"),"MZ isolated ARAD fixture");File.WriteAllText(Path.Combine(client,"Script.pvf"),"isolated pvf");
        var dll=Path.Combine(client,"D95Native.dll");File.WriteAllText(dll,@"MZ Low\DNF95\ D95 isolation:");
        check(ClientDirectoryDiscovery.Find("",client,temp,null,temp,spec)==client,"95 discovers ARAD client without DNF executable");
        var old=Path.Combine(temp,"s5a3-client");ClientDirectoryChecks.SeedClientStructure(old);
        check(!ClientDirectoryDiscovery.Resolve(old,spec:spec).IsValid,"95 rejects 90 client before updating");
        File.WriteAllText(Path.Combine(client,"DNF.exe"),"MZ old client");
        check(!ClientDirectoryDiscovery.Resolve(client,spec:spec).IsValid,"95 rejects mixed 90 and 95 directory");File.Delete(Path.Combine(client,"DNF.exe"));
        string Hash(string name)=>Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Path.Combine(client,name))));
        var installed=profile with { ExeSha256=Hash("ARAD.exe"),PvfSha256=Hash("Script.pvf") };
        await GameContract.VerifyClient(client,installed);check(true,"95 verifies ARAD PVF and isolation component");
        File.WriteAllText(dll,"MZ missing isolation");
        try { await GameContract.VerifyClient(client,installed);throw new Exception("accepted missing isolation"); } catch(InvalidDataException) { check(true,"95 rejects unisolated component"); }
        File.WriteAllText(dll,@"MZ Low\DNF95\ D95 isolation:");
        var local=installed with { ApiUrl="", CertificateSha256="", UpdatePublicKey="", GameHost="127.0.0.1", ChannelServerId=2,
            ExeSha256="", PvfSha256="", DefaultClientDirectory=client };
        await GameContract.VerifyClient(client,local);
        File.WriteAllText(Path.Combine(client,"Script.pvf"),"operator modified local pvf");
        await GameContract.VerifyClient(client,local);
        check(true,"local direct accepts modified assets only with omitted hashes");
        Reject(()=>GameContract.VerifyClient(client,local with { PvfSha256=installed.PvfSha256 }).GetAwaiter().GetResult(),"local direct still checks an explicitly pinned PVF");
        Reject(()=>GameContract.VerifyClient(client,local with { ExeSha256=new('0',64) }).GetAwaiter().GetResult(),"local direct still checks an explicitly pinned executable");
        Reject(()=>GameContract.VerifyClient(client,installed with { ExeSha256="", PvfSha256="" }).GetAwaiter().GetResult(),"online 95 cannot omit asset hashes");
        foreach(var name in new[]{"ARAD.exe","Script.pvf","D95Native.dll"}) {
            var path=Path.Combine(client,name);var bytes=File.ReadAllBytes(path);
            File.WriteAllBytes(path,[]);
            Reject(()=>GameContract.VerifyClient(client,local).GetAwaiter().GetResult(),"local direct rejects empty "+name);
            File.Delete(path);
            Reject(()=>GameContract.VerifyClient(client,local).GetAwaiter().GetResult(),"local direct rejects missing "+name);
            File.WriteAllBytes(path,bytes);
        }
        File.WriteAllText(dll,"MZ no isolation");
        Reject(()=>GameContract.VerifyClient(client,local).GetAwaiter().GetResult(),"local direct still requires isolation markers");
        File.WriteAllText(dll,@"MZ Low\DNF95\ D95 isolation:",Encoding.Unicode);
        await GameContract.VerifyClient(client,local);check(true,"local direct accepts UTF16 isolation markers");
        File.WriteAllText(dll,@"MZ Low\DNF95\ D95 isolation:");
        File.WriteAllText(Path.Combine(client,"Script.pvf"),"isolated pvf");
        var localState=Path.Combine(temp,"s5a9-local-state");Directory.CreateDirectory(localState);
        File.WriteAllText(Path.Combine(localState,"bootstrap.json"),"obsolete remote metadata");
        using(var engine=new LauncherEngine(local,localState)) {
            check(engine.State.Phase=="ready"&&engine.State.CanLogin&&!engine.State.UpdatesEnabled&&engine.State.Source=="本机直连", "local direct startup is ready without remote trust or metadata");
            var phases=new List<string>();engine.Changed+=s=>phases.Add(s.Phase);
            check(!await engine.AutomaticUpdate(0),"local direct automatic update is a no-op");
            await engine.Check();
            check(phases.All(p=>p=="ready")&&engine.State.Message=="本机直连模式（127.0.0.1:23100），启动服务端后即可登录。", "local direct checks never enter remote/error phases");
            check(JsonSerializer.Serialize(engine.State,WireJson.Default.State).Contains("\"updatesEnabled\":false"),"local direct capabilities reach Host JSON");
        }
        var localDoctor=new DoctorContext(local,client,localState,null,new(true,"on","",[],[]));
        check((await NetworkAndUdpCheck.Https(localDoctor,default)).Status=="skipped","local direct Doctor HTTPS skips without constructing transport");
        var low=Path.Combine(temp,"LocalLow");var cfg90=Path.Combine(low,"DNF","DNF.cfg");var cfg95=Path.Combine(low,"DNF95","DNF.cfg");
        Directory.CreateDirectory(Path.GetDirectoryName(cfg90)!);Directory.CreateDirectory(Path.GetDirectoryName(cfg95)!);
        File.WriteAllText(cfg90,"90 sentinel");File.WriteAllText(cfg95,"95 settings");
        Reject(()=>GameConfiguration.ResetFile(cfg90,true,()=>{},spec),"95 reset refuses 90 target before any write");
        var reset=GameConfiguration.ResetFile(cfg95,true,()=>{},spec);
        check(reset.Reset&&reset.BackupPath!.Contains(".DNF95-reset-")&&File.ReadAllText(reset.BackupPath)=="95 settings"&&File.ReadAllText(cfg90)=="90 sentinel"&&!File.Exists(cfg95),"95 reset backs up exact bytes and preserves 90 configuration");
        var native=NativeClientLog.Project("D95 isolation: password=secret-fixture account=fixture\nraw-secret-fixture\nerror=0xC0000005\n"+ClientProfileSpec.NativeArguments("example","password","192.0.2.1",23100));
        check(native.Contains("0XC0000005")&&!native.Contains("secret-fixture")&&!native.Contains("5f4dcc3b")&&!native.Contains("example"),"95 native log projects errors without raw credentials");
        var command=ClientProfileSpec.NativeArguments("example","password","192.0.2.1",23100);
        check(!DiagnosticPrivacy.Text(command).Contains("5f4dcc3b"),"diagnostics redact native argument string");
        File.WriteAllText(Path.Combine(client,"d95_native.log"),"D95 isolation: private-fixture\nerror=0xC0000005");
        var storage=new DiagnosticStorage(Path.Combine(temp,"s5a9-native-export"));
        var sid=Guid.NewGuid().ToString("N");storage.Save(DiagnosticChecks.Job(sid));
        var exported=storage.Export(sid,Path.Combine(temp,"s5a9-native.zip"),nativeLog:NativeClientLog.Summary(client));
        using(var zip=ZipFile.OpenRead(exported.Path)) {
            using var reader=new StreamReader(zip.GetEntry("summary.txt")!.Open());
            var summary=reader.ReadToEnd();
            check(summary.Contains("d95_native.log")&&summary.Contains("0XC0000005")&&!summary.Contains("private-fixture")&&zip.GetEntry("d95_native.log") is null,"95 exported ZIP includes bounded native facts without raw log");
        }
        using(var engine=new LauncherEngine(installed with { DefaultClientDirectory=client },Path.Combine(temp,"s5a9-state"))) {
            check(engine.State.ServerProfile=="s5a9"&&!engine.State.RegistrationEnabled&&!engine.State.PasswordChangeEnabled&&engine.State.UpdatesEnabled,"95 online UI capabilities keep updates and optional registration");
        }
        var launches=Path.Combine(temp,"s5a9-admission");
        using(var first=new NativeAccountLaunch(profile,"example",launches)) {
            Reject(()=>{using var duplicate=new NativeAccountLaunch(profile,"EXAMPLE",launches);},"95 same-account concurrent launch rejected");
            using var other=new NativeAccountLaunch(profile,"another",launches);check(true,"95 different-account launch admitted");
        }
        check(NativeAccountLaunch.Key(profile,"example")!=NativeAccountLaunch.Key(profile with{GameHost="192.0.2.2"},"example"),"95 account admission scoped to server");
        if(OperatingSystem.IsWindows()) {
            File.WriteAllText(Path.Combine(launches,NativeAccountLaunch.Key(profile,"reused-pid")+".process"),"4 1");
            using var reused=new NativeAccountLaunch(profile,"reused-pid",launches);
            check(true,"95 stale receipt reused by protected System PID 4 does not lock account");
        }
        await ProcessReceipt(temp,profile,launches,check,Reject);
    }
    private static async Task ProcessReceipt(string temp,PlayerProfile profile,string launches,Action<bool,string> check,Action<Action,string> reject)
    {
        if(!OperatingSystem.IsWindows())return;
        var directory=Path.Combine(temp,"s5a9-process");Directory.CreateDirectory(directory);
        foreach(var source in Directory.GetFiles(AppContext.BaseDirectory))File.Copy(source,Path.Combine(directory,Path.GetFileName(source)),true);
        File.Copy(Path.Combine(AppContext.BaseDirectory,"Launcher.EngineTests.exe"),Path.Combine(directory,"ARAD.exe"));
        var start=new ProcessStartInfo(Path.Combine(directory,"ARAD.exe"),"--s5a9-process-fixture") { UseShellExecute=false,CreateNoWindow=true,RedirectStandardInput=true,RedirectStandardOutput=true,RedirectStandardError=true };
        using var child=Process.Start(start)!;
        try {
            check(await child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10))=="ready","95 isolated process fixture ready");
            File.WriteAllText(Path.Combine(launches,NativeAccountLaunch.Key(profile,"persisted")+".process"),child.Id+" 1");
            using(var stale=new NativeAccountLaunch(profile,"persisted",launches))
                check(true,"95 matching process name with different creation time releases stale receipt");
            using(var lease=new NativeAccountLaunch(profile,"persisted",launches))lease.Started(child);
            reject(()=>{using var duplicate=new NativeAccountLaunch(profile,"persisted",launches);},"95 same account remains blocked after launcher lease closes");
            await child.StandardInput.WriteLineAsync("exit");await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            using var next=new NativeAccountLaunch(profile,"persisted",launches);check(true,"95 exited process releases account admission");
            using var unavailable=new Process();
            next.Started(unavailable);
            check(true,"95 admission cleanup tolerates unavailable process identity");
        } finally { if(!child.HasExited){child.Kill();await child.WaitForExitAsync();} }
    }
}
