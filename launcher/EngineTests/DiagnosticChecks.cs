using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dnf90.Launcher.Diagnostics;

internal static class DiagnosticChecks
{
    internal static DiagnosticLine Line(string session, int n, double time, bool full = true, string type = "event", Dictionary<string, DiagnosticField>? fields = null, long baseSequence = 1)
    {
        var r = new DiagnosticRecord(n, new DateTime(2026, 10, 20, 6, 0, 0, DateTimeKind.Utc).AddMilliseconds(time).ToString("O"), time, type, "fixture", session, .1, "ok", fields ?? [], full ? "full" : "delta", full ? null : baseSequence);
        var raw = JsonSerializer.SerializeToUtf8Bytes(r, DiagnosticJson.Default.DiagnosticRecord);
        return new([.. raw, 10], time, full, type);
    }
    internal static DiagnosticSave Job(string session, int records = 3)
    {
        var id = Guid.NewGuid().ToString("N"); var time = new DateTime(2026, 10, 20, 6, 0, 0, DateTimeKind.Utc);
        return new(new(session, id, new string('a', 64), new string('b', 64), 0, "synthetic", "fixture_complete", records, 0, 0, 0, false, ["synthetic_fixture_no_player_data"], ["basic", "performance"], 10000),
            Enumerable.Range(1, records).Select(i => Line(session, i, i * 5, true, i == 1 ? "identity" : "performance", new() { ["cpu_pct"] = new(0), ["hung"] = new(null, "not_applicable", "fixture") })).ToArray(), time.AddMilliseconds(5).ToString("O"), time.AddMilliseconds(records * 5).ToString("O"));
    }
    internal static string Entry(string path, string name)
    {
        using var zip = ZipFile.OpenRead(path); using var reader = new StreamReader(zip.GetEntry(name)!.Open()); return reader.ReadToEnd();
    }
    internal static string Text(string path)
    {
        using var zip = ZipFile.OpenRead(path);
        return string.Join("\n", zip.Entries.Select(entry => { using var reader = new StreamReader(entry.Open()); return reader.ReadToEnd(); }));
    }
    internal static DiagnosticRecord[] Rows(string path) => new[] { "events.jsonl", "telemetry.jsonl" }.SelectMany(name => Entry(path, name).Split('\n', StringSplitOptions.RemoveEmptyEntries))
        .Where(line => !line.Contains("\"type\":\"trace_gap\""))
        .Select(line => JsonSerializer.Deserialize(line, DiagnosticJson.Default.DiagnosticRecord)!).OrderBy(x => x.Sequence).ToArray();
    internal static void VerifyLog(string path, Action<bool, string> check)
    {
        using var zip = ZipFile.OpenRead(path);
        check(zip.GetEntry("events.jsonl")!.Length <= 512 * 1024 && zip.GetEntry("telemetry.jsonl")!.Length <= 128 * 1024, "both exported tracks obey independent byte budgets");
        var rows = Rows(path); long sequence = 0;
        foreach (var row in rows) { check(row.Sequence > sequence, "exported records remain monotonically ordered"); sequence = row.Sequence; }
        check(Entry(path, "summary.txt").Contains("+08:00") && Entry(path, "integrity.json").Contains("launch_instance_id"), "single ZIP includes Beijing summary and launch completeness");
    }
    internal static async Task Run(string temp, Action<bool, string> check)
    {
        await DiagnosticWriterChecks.Run(temp, check);
        await CrashDiagnosticsChecks.Run(temp, check);
        var root = Path.Combine(temp, "diagnostics-storage"); var storage = new DiagnosticStorage(root);
        var exports = Path.Combine(temp, "exports"); Directory.CreateDirectory(exports);
        var sid = Guid.NewGuid().ToString("N"); var job = Job(sid);
        storage.Save(job); var target = Path.Combine(exports, "玩家日志.zip");
        storage.Export(sid, target); VerifyLog(target, check);
        storage.Save(job with { Lines = [Line(sid, 4, 20)] }); storage.Save(job with { Lines = [Line(sid, 4, 20)] });
        check(storage.ReadIndex(sid)!.Summary.Records == 4, "repeated storage snapshot does not duplicate sequences");
        var previous = File.ReadAllBytes(target); var local = Path.Combine(root, sid + ".zip"); var original = File.ReadAllBytes(local);
        File.WriteAllBytes(local, [1, 2, 3]);
        try { storage.Export(sid, target); check(false, "corrupt stored ZIP accepted"); }
        catch (InvalidDataException) { check(File.ReadAllBytes(target).SequenceEqual(previous), "failed export preserves existing destination"); }
        File.WriteAllBytes(local, original);
        var expected = new List<string>();
        for (var i = 0; i < 7; i++) { var next = Job(Guid.NewGuid().ToString("N")) with { StartedUtc = DateTime.UtcNow.AddMinutes(i).ToString("O") }; storage.Save(next); expected.Add(next.Summary.SessionId); }
        check(storage.List().Select(x => x.SessionId).SequenceEqual(expected.TakeLast(5).Reverse()) && Directory.GetFiles(root, "*.zip").Length == 5, "local ZIP rotation retains exactly latest five sessions");
        storage.Save(job); check(storage.List().All(x => x.SessionId != sid), "older active session cannot displace newer retained launches");
        await DoctorChecks.Run(temp, check);
        var serviceRoot = Path.Combine(temp, "diagnostic-lifecycle");
        using (var service = new DiagnosticService(serviceRoot)) {
            service.Configure(new(true, ConsentVersion: DiagnosticOptions.CurrentConsent), "", "", 0);
            service.Event("login_started"); service.Event("login_error", 42, -1);
            await Until(() => service.Status.Clips.Length > 0, "prelaunch failure persists");
            service.Configure(new(false), "", "", 0); await Until(() => !service.Status.Enabled, "disable stops collection");
            check(!service.Status.Enabled, "disable stops basic collection");
        }
        if (OperatingSystem.IsWindows()) { await Native(temp, check); await MultipleGames(temp, check); }
    }
    private static async Task Native(string temp, Action<bool, string> check)
    {
        using var child = Process.Start(new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardInput = true, ArgumentList = { "--diagnostic-process-child" } })!;
        try {
            _ = await child.StandardOutput.ReadLineAsync();
            using var read = new ReadOnlyGameProcess(child.Id, Environment.ProcessPath!, child.StartTime.ToUniversalTime().ToFileTimeUtc());
            read.VerifyImage(); check(read.Version is "pe32" or "pe64" && ReadOnlyGameProcess.Access == 0x1000, "native process identity and static image use limited query rights");
            check(read.Performance()["cpu_total_ms"].Status == "ok", "native limited-query process metrics");
            var performance = read.Performance();
            check(performance["virtual_size_bytes"].Value > 0 && performance["system_commit_limit_bytes"].Value >= performance["system_commit_total_bytes"].Value &&
                read.StaticImage()["image_pointer_bits"].Value == IntPtr.Size * 8 && read.StaticImage()["large_address_aware"].Value is 0 or 1, "commit, virtual space, architecture and LAA are independently recorded");
            var rejected = false; try { using var wrong = new ReadOnlyGameProcess(child.Id, Environment.ProcessPath!, 1); } catch (InvalidDataException) { rejected = true; }
            check(rejected, "PID creation mismatch rejected");
            rejected = false; try { using var wrong = new ReadOnlyGameProcess(child.Id, Path.Combine(temp, "wrong.exe")); } catch (InvalidDataException) { rejected = true; }
            check(rejected, "EXE path mismatch rejected");
            child.StandardInput.WriteLine("exit"); await child.WaitForExitAsync();
            check(read.Exited(out var code) && code == 259, "exit259 identified as terminated not PID reuse");
        } finally { if (!child.HasExited) child.Kill(); }
    }
    private static async Task Until(Func<bool> condition, string reason, int milliseconds = 10000)
    {
        var watch = Stopwatch.StartNew();
        while (!condition()) { if (watch.ElapsedMilliseconds > milliseconds) throw new Exception("Timed out: " + reason); await Task.Delay(50); }
    }
    private static async Task MultipleGames(string temp, Action<bool, string> check)
    {
        var client = Path.Combine(temp, "native-game-fixture"); Directory.CreateDirectory(client);
        foreach (var file in Directory.GetFiles(AppContext.BaseDirectory)) File.Copy(file, Path.Combine(client, Path.GetFileName(file)));
        var executable = Path.Combine(client, "DNF.exe"); File.Copy(Environment.ProcessPath!, executable);
        Process Start() => Process.Start(new ProcessStartInfo(executable) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardInput = true, ArgumentList = { "--diagnostic-process-child" } })!;
        using var a = Start(); using var b = Start();
        try {
            await a.StandardOutput.ReadLineAsync(); await b.StandardOutput.ReadLineAsync();
            var root = Path.Combine(temp, "multiple-games"); string[] ids;
            using (var service = new DiagnosticService(root)) {
                service.Configure(new(true, "connection", DiagnosticOptions.CurrentConsent), client, "", 0);
                service.Event("login_started"); service.Event("account_verified"); service.Track(a, executable); service.Event("process_started");
                service.Event("login_started"); service.Event("account_verified"); service.Track(b, executable); service.Event("process_started");
                await Until(() => service.Status.Instances.Count(i => i.Pid != 0 && i.Selected) == 2, "both automatically bound");
                ids = service.Status.Instances.Select(i => i.Id).ToArray();
                await Until(() => service.Status.Clips.Length == 2, "automatic per launch logs");
                check(service.Status.Clips.Length == 2, "dual instances save separately without any manual action");
                foreach (var id in ids) {
                    var exported = await service.Export(id, Path.Combine(temp, id + ".zip")); VerifyLog(exported.Path, check);
                    var rows = Rows(exported.Path);
                    check(rows.All(r => r.SessionId == id), "active export contains only selected launch");
                    var attempts = rows.Where(r => r.Fields.ContainsKey("attempt")).Select(r => r.Fields["attempt"].Value).Distinct().ToArray();
                    check(attempts.Length == 1 && rows.Any(r => r.Reason == "account_verified"), "overlapping hash work preserves each launch connection events");
                }
                service.Configure(new(false), client, "", 0);
                await Until(() => !service.Status.Enabled, "disable ends collection");
                service.Configure(new(true, ConsentVersion: DiagnosticOptions.CurrentConsent), client, "", 0);
                await Until(() => service.Status.Instances.Length == 2, "reenable same games");
                check(service.Status.Instances.All(i => ids.Contains(i.Id)) && service.Status.Clips.Length == 2, "toggle resumes existing launch logs");
            }
            using (var recovered = new DiagnosticService(root)) {
                recovered.Configure(new(true, "connection", DiagnosticOptions.CurrentConsent), client, "", 0);
                await Until(() => recovered.Status.Instances.Count(i => i.Pid != 0 && i.Selected) == 2, "registry recovery");
                check(recovered.Status.Instances.Where(i => i.Pid != 0).All(i => ids.Contains(i.Id)), "launcher restart resumes same game launch logs");
                a.StandardInput.WriteLine("exit"); await a.WaitForExitAsync();
                await Until(() => recovered.Status.Instances.Count(i => i.Pid != 0) == 1, "exit detach");
                check(recovered.Status.Instances.Single(i => i.Pid != 0).Pid == b.Id, "exited game removed and surviving instance unaffected");
                foreach (var id in ids) { var exported = await recovered.Export(id, Path.Combine(temp, "recovered-" + id + ".zip")); VerifyLog(exported.Path, check); }
            }
        } finally { foreach (var p in new[] { a, b }) if (!p.HasExited) { p.StandardInput.WriteLine("exit"); await p.WaitForExitAsync(); } }
    }
    internal static void ProcessChild()
    {
        Console.WriteLine("ready"); Console.ReadLine(); Environment.Exit(259);
    }
}
