using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dnf90.Launcher;
using Dnf90.Launcher.Doctor;
using Dnf90.Launcher.Doctor.Checks;
using Dnf90.Launcher.Diagnostics;
using ServerS5A3;

internal static class DoctorTests
{
    private sealed class HttpFixture(Func<HttpResponseMessage> response) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => Task.FromResult(response());
    }
    private sealed class FirewallFixture : IDoctorFirewall
    {
        internal DoctorFirewallState State = new(false, []);
        internal int Adds, Removes;
        internal Action? BeforeRemove;
        public Task<DoctorFirewallState> Read(string path, CancellationToken token) => Task.FromResult(State);
        public Task<DoctorFirewallRule> Add(DoctorFirewallRule rule, CancellationToken token) { DoctorFirewall.RequireNoBlock(State); Adds++; State = State with { Rules = [..State.Rules, rule] }; return Task.FromResult(rule); }
        public Task RemoveExact(DoctorFirewallRule rule, CancellationToken token) {
            BeforeRemove?.Invoke();
            DoctorFirewall.RequireExactUndo(new(rule.ApplicationName, rule.Description.Split(':')[1], [rule]), State);
            Removes++; State = State with { Rules = State.Rules.Where(r => r.Name != rule.Name).ToArray() }; return Task.CompletedTask;
        }
    }
    private static void RecentExitArchives(DoctorContext context, Action<bool,string> check)
    {
        var started=DateTimeOffset.UtcNow.AddMinutes(-120);
        foreach(var seconds in new[]{6900,5,15,16,-1}) {
            var id=Guid.NewGuid().ToString("N"); var job=DiagnosticChecks.Job(id);
            var created=started.ToString("O"); var ended=started.AddSeconds(seconds).ToString("O");
            var summary=job.Summary with {Integrity=new(id,id,123,created,1,2,created,ended)};
            var journal=new DiagnosticJournal();
            journal.Add(new(1,created,0,"identity","fixture",id,0,"ok",[],"session_start"));
            journal.Add(new(2,ended,Math.Max(0,seconds*1000),"event","process",id,0,"ok",new(){["exit_code"]=new(0xC0000005)},"process_exited"));
            var state=Path.Combine(context.StateRoot,"exit-"+seconds);
            var storage=new DiagnosticStorage(Path.Combine(state,"diagnostics","logs"));
            storage.Save(job with {Summary=summary,Lines=[],StartedUtc=created,EndedUtc=ended,
                Archive=journal.Snapshot(new(summary,created,ended,2,Math.Max(0,seconds*1000),journal.EventBytes,6))});
            var card=RecentFailureCheck.Check(context with {StateRoot=state,Diagnostics=context.Diagnostics with {Clips=storage.List()}});
            var expected=seconds>15?$"游戏运行约 {(seconds==6900?115:1)} 分钟后异常退出":"游戏启动后提前退出";
            check(card.Message.Contains(expected)&&card.Message.Contains("0xC0000005")&&
                (seconds<=15||!card.Message.Contains("游戏启动后提前退出")), "doctor12 archived process lifetime determines runtime or early exit: "+seconds);
        }
    }
    private static async Task ProbeBudgets(Action<bool,string> check)
    {
        var service=new DoctorService();
        var fast=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        service.Changed+=()=> {if(service.Latest?.Cards.Any(c=>c.Id=="fast")==true)fast.TrySetResult();};
        var watch=Stopwatch.StartNew();
        var scan=service.Run([new("fast","fast",_=>Task.FromResult(new DoctorCard("fast","fast","passed","",[]))),
            ..new[]{"03_security","04_firewall"}.Select(id=>new DoctorCheck(id,id,async token=> {
                await Task.Delay(2200,token);return new(id,id,"passed","",[]);
            }))]);
        await fast.Task.WaitAsync(TimeSpan.FromSeconds(1));
        check(!scan.IsCompleted,"doctor fast result is published while system probes are still running");
        var report=await scan;
        check(report.Cards.All(c=>c.Status=="passed")&&watch.Elapsed<TimeSpan.FromSeconds(5),
            "doctor security/firewall tolerate startup beyond old budget and run concurrently");
    }
    internal static async Task Run(string temporary, Action<bool,string> check)
    {
        void Reject(Action action, string label) { try { action(); } catch (Exception e) when (e is InvalidDataException or IOException or InvalidOperationException or JsonException or UnauthorizedAccessException) { check(true, label); return; } throw new Exception("accepted: " + label); }
        async Task RejectAsync(Func<Task> action, string label) { try { await action(); } catch (Exception e) when (e is InvalidDataException or IOException or InvalidOperationException or JsonException or UnauthorizedAccessException) { check(true, label); return; } throw new Exception("accepted: " + label); }
        var root = Path.Combine(temporary, "doctor"); Directory.CreateDirectory(root);
        await DoctorSystemChecks.Run(root, check);
        var client = Path.Combine(root, "client"); ClientDirectoryChecks.SeedClientStructure(client);
        var state = Path.Combine(root, "state"); Directory.CreateDirectory(state);
        using var key = RSA.Create(2048);
        var profile = new PlayerProfile("https://127.0.0.1:65534", new('a',64), key.ExportSubjectPublicKeyInfoPem(), "", "127.0.0.1", 65534,
            Trust.Digest(File.ReadAllBytes(Path.Combine(client,"DNF.exe"))), Trust.Digest(File.ReadAllBytes(Path.Combine(client,"Script.pvf"))), client);
        var content = new ContentRelease("1", "fixture", "stable", 1, new('b',64), "https://127.0.0.1", "", [
            new("DNF.exe",new FileInfo(Path.Combine(client,"DNF.exe")).Length,profile.ExeSha256,true,"","",0),
            new("Script.pvf",new FileInfo(Path.Combine(client,"Script.pvf")).Length,profile.PvfSha256,true,"","",0)]);
        var ctx = new DoctorContext(profile, client, state, content, new(true,"on","",[],[]));
        ctx = ctx with { LocalPaths = new(root, root, Path.Combine(root,".purplemagic"), state, null, false) };
        Directory.CreateDirectory(ctx.DataRoot);
        File.WriteAllText(Path.Combine(ctx.DataRoot,"portable-last-error.log"),"win32=112");
        check(RecentFailureCheck.Check(ctx).Message.Contains("磁盘空间不足"), "doctor reads failure log only from derived data root");
        var before = Directory.GetFiles(client, "*", SearchOption.AllDirectories);
        check(PathAndFilesCheck.PathCheck(ctx).Status=="passed", "doctor01 directory ACL check succeeds without writes");
        var legacyCard=PathAndFilesCheck.PathCheck(ctx with { LocalPaths=ctx.Paths with { IsLegacyAppDataInstall=true } });
        check(legacyCard.Status=="info" && legacyCard.Message.Contains("非必须") && legacyCard.Message.Contains("可直接正常游玩"), "doctor01 legacy entry is optional information, not a fault");
        check(before.SequenceEqual(Directory.GetFiles(client,"*",SearchOption.AllDirectories)), "doctor01 no write probe files created");
        check(PathAndFilesCheck.PathCheck(ctx with {ClientDirectory=""}).Status=="error", "doctor01 empty directory error");
        check(PathAndFilesCheck.Files(ctx, default).Status=="info", "doctor02 quick size scan never claims fresh SHA verification");
        using(var pvf = new FileStream(Path.Combine(client,"Script.pvf"),FileMode.Open,FileAccess.ReadWrite,FileShare.None))
            check(PathAndFilesCheck.Files(ctx, default).Status=="info", "doctor02 locked large content is not opened or hashed");
        check(PathAndFilesCheck.Files(ctx with {Content=content with {Files=[content.Files[0] with {Length=1},content.Files[1]]}},default).Status=="error", "doctor02 signed size mismatch red");
        var cacheReport=Path.Combine(state,"content-check.txt");
        File.WriteAllText(cacheReport, profile.ExeSha256+"\n"+profile.PvfSha256);
        File.SetLastWriteTimeUtc(cacheReport, DateTime.UtcNow.AddSeconds(1));
        using(var pvf = new FileStream(Path.Combine(client,"Script.pvf"),FileMode.Open,FileAccess.ReadWrite,FileShare.None)) {
            var cached=PathAndFilesCheck.Files(ctx,default);
            check(cached.Status=="passed" && cached.Actions.Contains("repair_client"), "doctor02 cached signature history passes size check without opening locked PVF and keeps repair action");
        }
        File.SetLastWriteTimeUtc(cacheReport, DateTime.UtcNow.AddDays(-1));
        check(PathAndFilesCheck.Files(ctx,default).Status=="info", "doctor02 stale signature history remains informational");
        var pendingJournal=Path.Combine(client,".dnf90-update","journal.json");
        Directory.CreateDirectory(Path.GetDirectoryName(pendingJournal)!); File.WriteAllText(pendingJournal,"{}");
        check(PathAndFilesCheck.Files(ctx,default).Status=="warning", "doctor02 incomplete transaction still warns");
        File.Delete(pendingJournal);
        check(SecurityAndDefenderCheck.Describe(new(false,false,false,false)).Status=="skipped", "doctor03 unavailable WMI/Defender skipped");
        check(SecurityAndDefenderCheck.Describe(new(true,true,true,false)).Status=="error", "doctor03 quarantine evidence red");
        check(SecurityAndDefenderCheck.Describe(new(true,true,false,true)).Status=="info", "doctor03 third party antivirus guidance");
        check(FirewallCheck.Describe(new(false,[])).Status=="warning", "doctor04 missing allow rule warning");
        check(FirewallCheck.Describe(new(true,[])).Actions.Length==0, "doctor04 GPO prevents auto-fix action");
        check(RuntimeAndProcessCheck.Runtime().Id=="05_runtime", "doctor05 runtime check returns concrete OS result");
        check(RuntimeAndProcessCheck.Processes(ctx).Message.Contains("登录器所在磁盘") && RuntimeAndProcessCheck.Processes(ctx).Message.Contains("客户端所在磁盘"), "doctor06 reports both actual drive budgets");
        Reject(()=>RuntimeAndProcessCheck.GameProcesses(""), "doctor06 empty path cannot target working directory");
        File.WriteAllText(Path.Combine(state,"preferences.json"),"{broken");
        check(RuntimeAndProcessCheck.Configuration(ctx).Status=="error", "doctor07 invalid JSON configuration rejected");
        File.WriteAllText(Path.Combine(state,"preferences.json"),"{\"clientDirectory\":null}");
        check(RuntimeAndProcessCheck.Configuration(ctx).Status=="error", "doctor07 null preference rejected");
        File.Delete(Path.Combine(state,"preferences.json"));
        using(var http = new HttpClient(new HttpFixture(()=>new(HttpStatusCode.OK){Headers={Date=DateTimeOffset.UtcNow}})))
            check((await NetworkAndUdpCheck.Https(ctx,default,http)).Status=="passed", "doctor08 HTTPS fixture and matching time pass");
        using(var http = new HttpClient(new HttpFixture(()=>new(HttpStatusCode.OK){Headers={Date=DateTimeOffset.UtcNow.AddHours(-1)}})))
            check((await NetworkAndUdpCheck.Https(ctx,default,http)).Status=="error", "doctor08 clock drift red");
        check((await NetworkAndUdpCheck.Channel(ctx,default)).Message.Contains("C01"), "doctor09 preserves channel error classification");
        check(NetworkAndUdpCheck.Adapters().Id=="10_network", "doctor10 read-only adapter probe returns bounded card");
        check(RecentFailureCheck.Check(ctx with {RecentFailure="fixture failure"}).Status=="error", "doctor12 reports concrete last failure");
        var exit = new DiagnosticRecord(1,DateTimeOffset.UtcNow.ToString("O"),0,"event","process","fixture",0,"ok",new(){["exit_code"]=new(0)},"process_exited");
        check(!RecentFailureCheck.IsFailure(exit), "doctor12 normal exit is not a failure");
        check(RecentFailureCheck.IsFailure(exit with {Fields=new(){["exit_code"]=new(5)}}), "doctor12 nonzero exit is a failure");
        var native = new NativeExceptionRecord("0xc0000005","0",true,1,"e",null,"none","0","0",0,[],"ok",null,null,null);
        var caught = exit with {Reason="native_exception",Evidence=new("native",Native:new(native,null!,null!,[],null!,[],"",new(),0,false))};
        check(!RecentFailureCheck.IsFailure(caught), "doctor12 handled first chance exception is not a crash");
        check(RecentFailureCheck.IsFailure(caught with {Evidence=caught.Evidence! with {Native=caught.Evidence!.Native! with {Exception=native with {FirstChance=false}}}}), "doctor12 unhandled exception is a crash");

        RecentExitArchives(ctx, check);
        await ProbeBudgets(check);
        var service = new DoctorService(); var slow = new TaskCompletionSource<DoctorCard>(TaskCreationOptions.RunContinuationsAsynchronously); var calls=0;
        DoctorCheck[] checks = [new("slow","slow",_=>{Interlocked.Increment(ref calls);return slow.Task;}),new("ok","ok",_=>Task.FromResult(new DoctorCard("ok","ok","passed","",[])))];
        var watch=Stopwatch.StartNew(); var first=service.Run(checks); var second=service.Run(checks);
        check(ReferenceEquals(first,second), "doctor scans share one in-flight task");
        var result=await first; check(watch.Elapsed<TimeSpan.FromSeconds(3)&&result.Cards[0].Status=="skipped", "doctor hung provider skipped within two-second budget");
        for(var n=0;n<5;n++)await service.Run(checks);
        check(calls==1, "doctor repeated scans cannot leak a new blocked OS thread");
        slow.SetResult(new("slow","slow","passed","old",[])); await Task.Delay(30);
        result=await service.Run([new("slow","slow",_=>Task.FromResult(new DoctorCard("slow","slow","warning","new context",[])))]);
        check(result.Cards.Single().Message=="new context", "doctor completed task cannot serve stale scan context");
        result=await service.Run([new("01_path","path",_=>Task.FromResult(new DoctorCard("01_path","path","error","",[]))),new("09_channel","channel",_=>Task.FromResult(new DoctorCard("09_channel","channel","error","",[])))],focusedCheck:"09_channel");
        check(result.Cards[0].Id=="09_channel","doctor failed stage is prioritized within its severity group");
        result=await service.Run(ctx); check(result.Cards.Length==12&&result.Cards.Select(c=>c.Id).Distinct().Count()==12, "doctor all twelve production checks complete including unavailable providers");

        var legacyReport=result with {Cards=result.Cards.Select(c=>c.Id==legacyCard.Id?legacyCard:c).ToArray()};
        var legacyBytes=DoctorBundle.Encode(legacyReport); DoctorBundle.Validate(legacyBytes);
        using(var encoded=JsonDocument.Parse(legacyBytes))
            check(encoded.RootElement.GetProperty("cards").EnumerateArray().Single(c=>c.GetProperty("id").GetString()=="01_path").GetProperty("status").GetString()=="info", "doctor full legacy report encodes and validates info without changing its status");
        check(new[]{"passed","info","skipped","warning","error"}.OrderBy(DoctorText.Rank).SequenceEqual(new[]{"error","warning","skipped","info","passed"}), "doctor severity order separates informational and passed cards");
        Reject(()=>DoctorBundle.Encode(legacyReport with {Cards=[legacyCard with {Status="unknown"}]}), "doctor export still rejects unsupported statuses");

        var validArgs=new[]{"--doctor-fix","PurpleMagic.Doctor."+Guid.NewGuid().ToString("N"),"123","456"};
        check(DoctorElevatedHelper.ValidArguments(validArgs), "doctor helper accepts exact typed argv");
        check(!DoctorElevatedHelper.ValidArguments([..validArgs,"-Command","evil"])&&!DoctorElevatedHelper.ValidArguments(["--doctor-fix","a; calc","123","456"]), "doctor helper rejects command and pipe injection");
        var plan=new DoctorFirewallPlan(Guid.NewGuid().ToString("N"),DoctorFirewallAction.EnsureDnfAllowRules,DateTimeOffset.UtcNow.AddSeconds(55).ToString("O"),Path.Combine(client,"DNF.exe"),state,DoctorFirewall.Fingerprint(new(false,[])));
        var cancelled=await DoctorElevatedHelper.Start(plan,_=>throw new System.ComponentModel.Win32Exception(1223));
        check(!cancelled.Succeeded&&cancelled.Message.Contains("取消"),"doctor UAC cancellation 1223 returns without executing a plan");
        Reject(()=>JsonSerializer.Deserialize(JsonSerializer.Serialize(plan,DoctorJson.Default.DoctorFirewallPlan).TrimEnd('}')+",\"command\":\"evil\"}",DoctorJson.Default.DoctorFirewallPlan),"doctor plan unknown field injection rejected");
        Reject(()=>DoctorFirewall.ValidatePlan(plan with {ExpiresUtc=DateTimeOffset.UtcNow.AddMinutes(2).ToString("O")},DateTimeOffset.UtcNow),"doctor plan excess lifetime rejected");
        using(var held=new DoctorFileIdentity(plan.CanonicalExePath,profile)) Reject(()=>File.WriteAllText(plan.CanonicalExePath,"swapped"),"doctor execution identity holds deny-write handle");
        var original=File.ReadAllBytes(plan.CanonicalExePath); File.WriteAllText(plan.CanonicalExePath,"same path different binary");
        Reject(()=>new DoctorFileIdentity(plan.CanonicalExePath,profile).Dispose(),"doctor same path different binary denied"); File.WriteAllBytes(plan.CanonicalExePath,original);
        using(var bounded=new CancellationTokenSource(TimeSpan.FromSeconds(10)))
            await DoctorSystem.Run("Microsoft.PowerShell.Core\\Import-Module ($PSHOME+'\\Modules\\Microsoft.PowerShell.Management\\Microsoft.PowerShell.Management.psd1') -ErrorAction Stop; $ErrorActionPreference='Stop';$q=[Console]::In.ReadToEnd()|ConvertFrom-Json;New-Item -ItemType Junction -Path (Join-Path $q.exePath 'linked-client') -Target (Join-Path $q.exePath 'client')|Out-Null;'{}'",new(root),bounded.Token);
        var link=Path.Combine(root,"linked-client");
        try {
            Reject(()=>RootLocationGuard.Validate(link,true,0),"local data root guard refuses linked launcher root");
            Reject(()=>new DoctorFileIdentity(Path.Combine(link,"DNF.exe"),profile).Dispose(),"doctor executable junction substitution rejected before hashing");
            Reject(()=>DoctorFixer.Quarantine(link),"doctor orphan traversal refuses a junction before descending");
        } finally { Directory.Delete(link); }
        var payload=JsonSerializer.SerializeToUtf8Bytes(new Bootstrap("DNF90-Flutter",1,1,profile,[],content,null),WireJson.Default.Bootstrap);
        File.WriteAllBytes(Path.Combine(state,"bootstrap.json"),JsonSerializer.SerializeToUtf8Bytes(new SignedEnvelope(Convert.ToBase64String(payload),Convert.ToBase64String(key.SignData(payload,HashAlgorithmName.SHA256,RSASignaturePadding.Pss))),CoreJson.Default.SignedEnvelope));
        var store=new FirewallFixture(); DoctorFirewallReceipt? saved=null;
        var receipt=await DoctorFirewall.Execute(plan,profile,store,null,r=>saved=r,default);
        check(store.Adds==4&&saved==receipt&&receipt.Rules.Select(r=>r.Name).Distinct().Count()==4,"doctor creates four uniquely owned minimal rules with persisted fingerprints");
        plan=plan with {BaselineFingerprint=DoctorFirewall.Fingerprint(store.State)};
        await DoctorFirewall.Execute(plan,profile,store,receipt,_=>{},default); check(store.Adds==4,"doctor repeated ensure is idempotent");
        foreach(var drift in new[]{receipt.Rules[0] with {Action="block"},receipt.Rules[0] with {RemoteAddresses="*"},receipt.Rules[0] with {RemotePorts="443"},receipt.Rules[0] with {InterfaceTypes="lan"}}) {
            store.State=new(false,[drift,..receipt.Rules.Skip(1)]);
            await RejectAsync(()=>DoctorFirewall.Execute(plan with {Action=DoctorFirewallAction.UndoOwnedDnfRules,BaselineFingerprint=DoctorFirewall.Fingerprint(store.State)},profile,store,receipt,_=>{},default),"doctor undo refuses drift: "+(drift.Action=="block"?"Allow-to-Block":drift.RemoteAddresses=="*"?"RemoteAddresses":drift.RemotePorts=="443"?"RemotePorts":"InterfaceTypes"));
            check(store.Removes==0,"doctor drift leaves system policy untouched");
        }
        store.State=new(false,receipt.Rules);store.BeforeRemove=()=>store.State=new(false,[receipt.Rules[0] with {Action="block"},..receipt.Rules.Skip(1)]);
        await RejectAsync(()=>DoctorFirewall.Execute(plan with {Action=DoctorFirewallAction.UndoOwnedDnfRules},profile,store,receipt,_=>{},default),"doctor execution point rechecks drift after earlier inspection");store.BeforeRemove=null;
        foreach(var blocked in new[]{new DoctorFirewallState(true,[]),new(false,[receipt.Rules[0] with {Name="external",Grouping="",Action="block"}]),new(false,[receipt.Rules[0] with {Source="gpo"}])}) {
            store.State=blocked;
            await RejectAsync(()=>DoctorFirewall.Execute(plan with {BaselineFingerprint=DoctorFirewall.Fingerprint(blocked)},profile,store,null,_=>{},default),"doctor nonowned block/GPO stops automatic changes");
        }
        store.State=new(false,receipt.Rules);
        await DoctorFirewall.Execute(plan with {Action=DoctorFirewallAction.UndoOwnedDnfRules},profile,store,receipt,_=>{},default);
        check(store.Removes==4&&store.State.Rules.Length==0,"doctor undo removes exact original rules only");
        store.State=new(false,receipt.Rules.Take(2).ToArray());store.Adds=0;
        await DoctorFirewall.Execute(plan with {BaselineFingerprint=DoctorFirewall.Fingerprint(store.State)},profile,store,receipt,_=>{},default);
        check(store.Adds==2&&store.State.Rules.Length==4,"doctor interrupted creation completes only missing persisted intents");

        var cache=Path.Combine(root,"cache");var fullHash=new string('c',64);var hash=fullHash[..16];var install=Path.Combine(cache,hash);Directory.CreateDirectory(install);
        File.WriteAllText(Path.Combine(install,"launcher.id"),BundleInstaller.Marker);
        File.WriteAllText(Path.Combine(install,".portable.json"),JsonSerializer.Serialize(new {product="DNF90-Portable-v1",payloadSha256=fullHash,version="1.0.0"}));
        ctx = ctx with { LocalPaths = ctx.Paths with { InstallRoot=install, PortableCacheRoot=cache } };
        DoctorFixer.ValidatePortable(install,cache);
        var oldSlot=Path.Combine(cache,fullHash); Directory.CreateDirectory(oldSlot);
        File.WriteAllText(Path.Combine(oldSlot,"launcher.id"),BundleInstaller.Marker);
        File.Copy(Path.Combine(install,".portable.json"),Path.Combine(oldSlot,".portable.json"));
        DoctorFixer.ValidatePortable(oldSlot,cache);
        check(true,"doctor accepts verified 16 and 64 hex slots with full digest metadata");
        Directory.CreateDirectory(Path.Combine(install,"app"));File.WriteAllText(Path.Combine(install,"app","newer"),"newer app");
        Directory.CreateDirectory(Path.Combine(client,".dnf90-update"));
        var journal=Path.Combine(client,".dnf90-update","journal.json");File.WriteAllText(journal,"{preserve while locked}");
        foreach(var lockFile in new[]{Path.Combine(cache,"."+hash+".prepare.lock"),Path.Combine(install,".launcher-install.lock"),Path.Combine(client,".dnf90-update","update.lock")}) {
            using var occupied=new FileStream(lockFile,FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);
            Reject(()=>DoctorFixer.Clean(ctx,install,cache,()=>{}),"doctor occupied repair lock refuses cleanup: "+Path.GetFileName(lockFile));
            if(Path.GetFileName(lockFile) is "update.lock" or ".launcher-install.lock")
                check(RuntimeAndProcessCheck.Processes(ctx,install).Actions.Length==0,"doctor06 occupied locks disable process and cache actions");
            check(File.ReadAllText(journal)=="{preserve while locked}","doctor lock conflict occurs before any recovery mutation");
        }
        File.Delete(journal);
        var stage=Path.Combine(cache,hash+".stage-"+Guid.NewGuid().ToString("N")[..12]);Directory.CreateDirectory(stage);File.WriteAllText(Path.Combine(stage,"file"),"orphan");
        using(var occupied=new FileStream(Path.Combine(stage,"file"),FileMode.Open,FileAccess.Read,FileShare.Read))
            Reject(()=>DoctorFixer.Clean(ctx,install,cache,()=>{}),"doctor active orphan file reference blocks quarantine");
        DoctorFixer.Clean(ctx,install,cache,()=>{});
        check(!Directory.Exists(stage)&&Directory.GetDirectories(cache,"*.quarantine-*").Length==1,"doctor orphan cache quarantined reversibly");
        var longRoot=Path.Combine(root,new string('x',100));Directory.CreateDirectory(longRoot);
        for(var index=0;index<20;index++) {
            var orphan=Path.Combine(longRoot,"stage-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(orphan);
            File.WriteAllText(Path.Combine(orphan,"file"),"bounded fixture");DoctorFixer.Quarantine(orphan);
            if(Directory.Exists(orphan))throw new Exception("quarantine failed");
        }
        check(Directory.GetDirectories(longRoot,"*.quarantine-*").Length==20,"doctor native rename keeps UTF16 termination and long-path bounds across repeated calls");
        check(File.ReadAllText(Path.Combine(install,"app","newer"))=="newer app","doctor preserves newer self-updated app");
        File.WriteAllText(Path.Combine(install,".portable.json"),"{broken");Reject(()=>DoctorFixer.Clean(ctx,install,cache,()=>{}),"doctor damaged portable metadata preserved");
        check(File.ReadAllText(Path.Combine(install,".portable.json"))=="{broken","doctor never rebuilds unknown portable metadata");
        var identity=new DoctorProcess(123,456,plan.CanonicalExePath,false);
        check(!DoctorFixer.Matches(identity,identity with {Created=457},true),"doctor force gate rejects PID reuse creation time");
        check(!DoctorFixer.Matches(identity,identity,false)&&!DoctorFixer.Matches(identity,identity with {Path=Path.Combine(root,"DNF.exe")},true),"doctor force gate rejects user and path changes");
        using(var self=Process.GetCurrentProcess()) {
            var live=new DoctorProcess(self.Id,self.StartTime.ToUniversalTime().ToFileTimeUtc(),self.MainModule!.FileName!,true);
            using(DoctorFixer.OpenVerified(live))check(true,"doctor execution point verifies real Windows process identity");
            Reject(()=>DoctorFixer.OpenVerified(live with {Created=live.Created+1}).Dispose(),"doctor actual Win32 gate refuses reused PID before termination");
        }
        await RejectAsync(()=>new DoctorFixer().Close(ctx,new("close_processes",true,"unissued"),install),"doctor direct force request without prepared exact targets denied");

        await Udp(ctx,check,Reject,RejectAsync);
        var exported=DiagnosticStorage.ExportDoctorOnly(legacyReport,Path.Combine(root,"doctor.zip"));
        using(var zip=new System.IO.Compression.ZipArchive(File.OpenRead(exported.Path))) {
            check(zip.GetEntry("doctor-report.json") is not null,"doctor export includes bounded typed report");
            using(var reportStream=zip.GetEntry("doctor-report.json")!.Open()) {
                using var reportBytes=new MemoryStream();await reportStream.CopyToAsync(reportBytes);DoctorBundle.Validate(reportBytes.ToArray());
                using var reportJson=JsonDocument.Parse(reportBytes.ToArray());
                check(reportJson.RootElement.GetProperty("cards").EnumerateArray().Single(c=>c.GetProperty("id").GetString()=="01_path").GetProperty("status").GetString()=="info", "doctor legacy info survives real ZIP export and validation");
            }
            using var manifest=new StreamReader(zip.GetEntry("manifest.json")!.Open());var text=await manifest.ReadToEndAsync();
            check(text.Contains("incomplete_active")&&text.Contains("game_session_not_collected"),"doctor-only export never fabricates complete gameplay evidence");
        }
        var json=Encoding.UTF8.GetString(DoctorBundle.Encode(result with {Repairs=[new("test",true,"password=secret-value",DateTimeOffset.UtcNow.ToString("O"),"one-use")]}));
        check(!json.Contains("secret-value")&&!json.Contains("one-use")&&!json.Contains("mac_key"),"doctor export strips secrets and transient confirmation tokens");
    }
    private static async Task Udp(DoctorContext ctx, Action<bool,string> check, Action<Action,string> reject, Func<Func<Task>,string,Task> rejectAsync)
    {
        var grant=new DoctorUdpGrant(1,true,"0123456789abcdef","00112233445566778899aabbccddeeff",30064,DateTimeOffset.UtcNow.AddSeconds(30).ToString("O"),"http_egress_only",0);
        byte[][] nonces=[Convert.FromHexString("a1b2c3d4e5f60718"),Convert.FromHexString("1122334455667788"),new byte[8]];
        check(Convert.ToHexString(DoctorUdp.Request(grant,0,nonces[0])).ToLowerInvariant()=="504d5531010000000123456789abcdefa1b2c3d4e5f607181a41559ec5f191cd","doctor UDP vector1 request exact bytes");
        var rsp=Convert.FromHexString("504d553101000300a1b2c3d4e5f60718b532cde35ce70a248037bf4018041283");var ack=0;
        check(!DoctorUdp.Accept(grant,rsp,nonces,0,ref ack,out _),"doctor UDP rejects response for sequence never sent");
        check(DoctorUdp.Accept(grant,rsp,nonces,1,ref ack,out var flags)&&flags==3,"doctor UDP vector1 authenticated response");
        check(!DoctorUdp.Accept(grant,rsp,nonces,1,ref ack,out _),"doctor UDP replay rejected");
        foreach(var offset in new[]{0,4,5,6,7,8,16,31}) {var tampered=(byte[])rsp.Clone();tampered[offset]^=0x40;ack=0;check(!DoctorUdp.Accept(grant,tampered,nonces,7,ref ack,out _),"doctor UDP tamper rejected byte "+offset);}
        var second=grant with {grant_id="fedcba9876543210",mac_key="ffeeddccbbaa99887766554433221100",comparison_scope="game_tcp_session",connection_generation=7};
        check(Convert.ToHexString(DoctorUdp.Request(second,1,nonces[1])).ToLowerInvariant()=="504d553101010000fedcba987654321011223344556677886b1b1d79188ec852","doctor UDP vector2 request exact bytes");ack=0;
        check(DoctorUdp.Accept(second,Convert.FromHexString("504d5531010115001122334455667788c519b96ea67fe12495910170164c27bd"),nonces,2,ref ack,out flags)&&flags==0x15,"doctor UDP vector2 authenticated source mismatch");
        check(!DoctorUdp.Decode("{\"version\":1,\"enabled\":false,\"disabled_reason\":\"server_disabled\"}"u8.ToArray(),DateTimeOffset.UtcNow).enabled,"doctor UDP disabled vector3");
        var raw=JsonSerializer.Serialize(grant,DoctorJson.Default.DoctorUdpGrant);
        reject(()=>DoctorUdp.Decode(Encoding.UTF8.GetBytes(raw.TrimEnd('}')+",\"host\":\"evil\"}"),DateTimeOffset.UtcNow),"doctor UDP response cannot redirect destination");
        reject(()=>DoctorUdp.Decode(JsonSerializer.SerializeToUtf8Bytes(grant with {expires_utc=DateTimeOffset.UtcNow.AddSeconds(-1).ToString("O")},DoctorJson.Default.DoctorUdpGrant),DateTimeOffset.UtcNow),"doctor UDP expired grant rejected");
        foreach(var code in new[]{HttpStatusCode.NotFound,HttpStatusCode.NotImplemented,HttpStatusCode.TooManyRequests,HttpStatusCode.ServiceUnavailable,HttpStatusCode.OK}) {
            using var http=new HttpClient(new HttpFixture(()=>new(code){Content=new StringContent("{\"version\":1,\"enabled\":false,\"disabled_reason\":\"server_disabled\"}")}));
            var card=await DoctorUdp.Check(ctx,default,http);
            var disabled=code is HttpStatusCode.NotFound or HttpStatusCode.NotImplemented or HttpStatusCode.OK;
            check(card.Status==(disabled?"info":"skipped"),"doctor UDP disabled is informational; busy remains skipped: "+(int)code);
            if(disabled) check(card.Message=="当前服务端未启用 UDP 探针（正常现象，不影响游玩）。", "doctor UDP disabled message explains normal availability");
        }
        using(var http=new HttpClient(new HttpFixture(()=>new(HttpStatusCode.OK){Content=new StringContent(new string('x',16385))})))
            await rejectAsync(()=>DoctorUdp.Check(ctx,default,http),"doctor UDP HTTP response byte bound");
        using var server=new UdpClient(new IPEndPoint(IPAddress.Loopback,0));using var forged=new UdpClient(new IPEndPoint(IPAddress.Loopback,0));
        grant=grant with {probe_port=((IPEndPoint)server.Client.LocalEndPoint!).Port};
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var peer=Task.Run(async()=>{for(var n=0;n<3;n++) {var packet=await server.ReceiveAsync(timeout.Token);var reply=new byte[32];"PMU1"u8.CopyTo(reply);reply[4]=1;reply[5]=packet.Buffer[5];reply[6]=3;packet.Buffer.AsSpan(16,8).CopyTo(reply.AsSpan(8));
            HMACSHA256.HashData(Convert.FromHexString(grant.mac_key!).AsSpan(),[.."PMU1-RSP"u8,..Convert.FromHexString(grant.grant_id!),..reply.AsSpan(0,16)]).AsSpan(0,16).CopyTo(reply.AsSpan(16));
            await forged.SendAsync(reply,packet.RemoteEndPoint,timeout.Token);var bad=(byte[])reply.Clone();bad[31]^=1;await server.SendAsync(bad,packet.RemoteEndPoint,timeout.Token);await server.SendAsync(reply,packet.RemoteEndPoint,timeout.Token);await server.SendAsync(reply,packet.RemoteEndPoint,timeout.Token);
        }},timeout.Token);
        var result=await DoctorUdp.Probe(grant,IPAddress.Loopback,timeout.Token);await peer;
        check(result.Status=="passed"&&result.Message.Contains("3/3")&&result.Message.Contains("局内同源性未检查"),"doctor UDP live loopback rejects spoof/tamper/replay and keeps HTTP-only scope");
    }
}
