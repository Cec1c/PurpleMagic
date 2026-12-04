using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dnf90.Launcher.Diagnostics;

internal static class DiagnosticChecks
{
    internal static DiagnosticLine Line(string session, int n, double time, bool full = true, string type = "sample", Dictionary<string, DiagnosticField>? fields = null, long baseSequence = 1)
    {
        var r = new DiagnosticRecord(n, new DateTime(2026, 10, 20, 6, 0, 0, DateTimeKind.Utc).AddMilliseconds(time).ToString("O"), time, type, "fixture", session, .1, "ok", fields ?? [], full ? "full" : "delta", full ? null : baseSequence);
        var raw = JsonSerializer.SerializeToUtf8Bytes(r, DiagnosticJson.Default.DiagnosticRecord);
        return new([.. raw, 10], time, full, type);
    }
    internal static DiagnosticSave Job(string session, int records = 3)
    {
        var id = Guid.NewGuid().ToString("N"); var time = new DateTime(2026, 10, 20, 6, 0, 0, DateTimeKind.Utc);
        return new(new(session, id, new string('a', 64), new string('b', 64), 0, "synthetic", "fixture_complete", records, 0, 0, 0, false, ["synthetic_fixture_no_player_data"], ["basic", "performance"], 10000),
            Enumerable.Range(1, records).Select(i => Line(session, i, i * 5, true, i == 1 ? "identity" : "sample", new() { ["cpu_pct"] = new(0), ["unavailable"] = new(null, "unsupported", "fixture") })).ToArray(), time.AddMilliseconds(5).ToString("O"), time.AddMilliseconds(records * 5).ToString("O"));
    }
    internal static void VerifyLog(string path, Action<bool, string> check)
    {
        var lines = File.ReadAllLines(path); var sequence = 0L; double time = -1;
        check(JsonDocument.Parse(lines[0]).RootElement.GetProperty("type").GetString() == "log_header", "plain text log header");
        foreach (var line in lines.Skip(1).SkipLast(1)) {
            var row = JsonSerializer.Deserialize(line, DiagnosticJson.Default.DiagnosticRecord)!;
            check(row.Sequence > sequence && row.MonotonicMs >= time, "log sequence and time remain ordered"); sequence = row.Sequence; time = row.MonotonicMs;
        }
        check(JsonDocument.Parse(lines[^1]).RootElement.GetProperty("type").GetString() == "log_summary", "log includes final summary");
    }
    internal static async Task Run(string temp, Action<bool, string> check)
    {
        await CrashDiagnosticsChecks.Run(temp, check);
        check(!new DiagnosticOptions().Enabled, "diagnostics default off");
        var ring = new DiagnosticRing(1800); var sid = Guid.NewGuid().ToString("N");
        for (var i = 0; i < 1000; i++) ring.Add(Line(sid, i, i * 500, i % 10 == 0));
        var retained = ring.Snapshot(); check(ring.Bytes <= 1800 && ring.Overwritten > 0 && (retained.Length == 0 || retained.First().Full), "bounded ring retains complete delta base");
        var storageRoot = Path.Combine(temp, "diagnostics-storage"); var storage = new DiagnosticStorage(storageRoot);
        var exportRoot = Path.Combine(temp, "exports"); Directory.CreateDirectory(exportRoot);
        var job = Job(sid); storage.Save(job);
        var target = Path.Combine(exportRoot, "玩家日志.log");
        var export = storage.Export(sid, target); VerifyLog(export.Path, check);
        check(export.Bytes <= DiagnosticStorage.MaxLog && export.Path == target && File.ReadAllText(target).StartsWith("{"), "Save As exports real UTF8 .log to exact path");
        storage.Save(job with { Lines = [Line(sid, 4, 20)], EndedUtc = DateTime.UtcNow.ToString("O") });
        storage.Save(job with { Lines = [Line(sid, 4, 20)] });
        check(storage.List().Length == 1 && storage.ReadIndex(sid)!.Summary.Records == 4, "one launch accumulates batches without duplicate records");
        storage.Export(sid, target); VerifyLog(target, check);
        check(File.ReadAllLines(target).Length == 6, "Save As overwrite replaces complete file");
        var refused = false; try { storage.Export(sid, Path.ChangeExtension(target, ".zip")); } catch (InvalidDataException) { refused = true; }
        check(refused, "export requires log extension");
        var previous = File.ReadAllBytes(target); var local = Path.Combine(storageRoot, sid + ".log");
        var original = File.ReadAllBytes(local); var damaged = original.ToArray(); damaged[0] = (byte)'!'; File.WriteAllBytes(local, damaged);
        refused = false; try { storage.Export(sid, target); } catch (JsonException) { refused = true; }
        check(refused && File.ReadAllBytes(target).SequenceEqual(previous) && !Directory.EnumerateFiles(exportRoot, "*.writing").Any(), "failed export preserves old destination and removes partial file");
        File.WriteAllBytes(local, original); File.AppendAllText(local, "{partial crash");
        storage.Save(job with { Lines = [Line(sid, 5, 25)] });
        storage.Export(sid, target); VerifyLog(target, check);
        var expected = new List<string>();
        for (var i = 0; i < 7; i++) {
            var next = Job(Guid.NewGuid().ToString("N")) with { StartedUtc = DateTime.UtcNow.AddMinutes(i).ToString("O") };
            storage.Save(next); expected.Add(next.Summary.SessionId);
        }
        check(storage.List().Select(c => c.SessionId).SequenceEqual(expected.TakeLast(5).Reverse()) && File.Exists(export.Path), "exactly latest five launches retained, export untouched");
        storage.Save(job);
        check(storage.List().Length == 5 && storage.List().All(c => c.SessionId != sid), "old active launch cannot reenter latest five");
        foreach (var path in Directory.GetFiles(storageRoot, "*.log")) File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-8));
        check(storage.List().Length == 5, "five latest launches retained regardless of age");
        var largeStore = new DiagnosticStorage(Path.Combine(temp, "log-budget")); var largeId = Guid.NewGuid().ToString("N");
        var large = Job(largeId); var fields = Enumerable.Range(0, 300).ToDictionary(i => "fixture." + i, i => new DiagnosticField(i));
        for (var batch = 0; batch < 20; batch++) largeStore.Save(large with { Lines = Enumerable.Range(batch * 100 + 1, 100).Select(n => Line(largeId, n, n * 5, fields: fields)).ToArray() });
        var largeExport = largeStore.Export(largeId, Path.Combine(exportRoot, "large.log"));
        VerifyLog(largeExport.Path, check);
        var largeText = File.ReadAllText(largeExport.Path);
        check(largeExport.Bytes <= DiagnosticStorage.MaxLog && largeStore.ReadIndex(largeId)!.Summary.Truncated && largeText.Contains("\"sequence\":2000"),
            "log budget tail-rolls within 10 MiB, preserves newest tail records, and marks truncation");
        var fatal = new DiagnosticRecord(3000, DateTime.UtcNow.ToString("O"), 30000, "exception", "observer", largeId, 0, "partial",
            new() { ["first_chance"] = new(0) }, "native_exception", Evidence: new("native_exception", Stack: [new("DNF.exe", "0x0000007B")]));
        var fatalBytes = JsonSerializer.SerializeToUtf8Bytes(fatal, DiagnosticJson.Default.DiagnosticRecord);
        largeStore.Save(large with { Lines = [new([.. fatalBytes, 10], 30000, true, "exception")], CriticalTail = true });
        largeStore.Export(largeId, Path.Combine(exportRoot, "large-fatal.log"));
        check(File.ReadAllText(Path.Combine(exportRoot, "large-fatal.log")).Contains("native_exception") && largeStore.ReadIndex(largeId)!.LastSequence == 3000,
            "exception reserve preserves final crash after normal log capacity is exhausted");
        var exited = fatal with { Sequence = 3001, MonotonicMs = 30001, Type = "event", Reason = "game_exit", Evidence = null, Fields = new() { ["exit_code"] = new(-1073741819) } };
        var exitBytes = JsonSerializer.SerializeToUtf8Bytes(exited, DiagnosticJson.Default.DiagnosticRecord);
        largeStore.Save(large with { Lines = [new([.. exitBytes, 10], 30001, true, "event")] });
        largeStore.Export(largeId, Path.Combine(exportRoot, "large-exit.log"));
        check(File.ReadAllText(Path.Combine(exportRoot, "large-exit.log")).Contains("game_exit") && largeStore.ReadIndex(largeId)!.LastSequence == 3001, "exit has reserved capacity even after ordinary truncation");
        // Verify two-phase roll recovery: uncommitted .log.roll is discarded; committed .log.roll + .json.roll completes cleanly.
        var rollDir = Path.Combine(temp, "log-budget");
        File.WriteAllText(Path.Combine(rollDir, largeId + ".log.roll"), "{uncommitted");
        check(largeStore.ReadIndex(largeId)!.LastSequence == 3001 && !File.Exists(Path.Combine(rollDir, largeId + ".log.roll")), "uncommitted roll file is discarded without harming live log");
        var committedIdx = largeStore.ReadIndex(largeId)!;
        File.Copy(Path.Combine(rollDir, largeId + ".log"), Path.Combine(rollDir, largeId + ".log.roll"), true);
        File.WriteAllBytes(Path.Combine(rollDir, largeId + ".json.roll"), JsonSerializer.SerializeToUtf8Bytes(committedIdx, DiagnosticJson.Default.DiagnosticLogIndex));
        var recoveredExport = largeStore.Export(largeId, Path.Combine(exportRoot, "large-roll-recovered.log"));
        VerifyLog(recoveredExport.Path, check);
        check(!File.Exists(Path.Combine(rollDir, largeId + ".log.roll")) && !File.Exists(Path.Combine(rollDir, largeId + ".json.roll")), "committed paired roll completes cleanly on recovery");
        var legacyRoot = Path.Combine(temp, "legacy-schema"); Directory.CreateDirectory(legacyRoot);
        var legacyId = Guid.NewGuid().ToString("N"); var legacyJob = Job(legacyId);
        var legacyIndex = new DiagnosticLogIndex(legacyJob.Summary with { Records = 1 }, legacyJob.StartedUtc, legacyJob.EndedUtc, 1, 5, 0);
        var header = JsonSerializer.Serialize(new DiagnosticLogEnvelope("log_header", 3, "1.0.6", "at5t-readonly-1", legacyIndex), DiagnosticJson.Default.DiagnosticLogEnvelope);
        var legacyRecord = System.Text.Json.Nodes.JsonNode.Parse(legacyJob.Lines[0].Bytes)!; legacyRecord.AsObject().Remove("record_version");
        var legacyBytes = System.Text.Encoding.UTF8.GetBytes(header + "\n" + legacyRecord.ToJsonString() + "\n");
        File.WriteAllBytes(Path.Combine(legacyRoot, legacyId + ".log"), legacyBytes);
        File.WriteAllBytes(Path.Combine(legacyRoot, legacyId + ".json"), JsonSerializer.SerializeToUtf8Bytes(legacyIndex with { Bytes = legacyBytes.Length }, DiagnosticJson.Default.DiagnosticLogIndex));
        var legacyStore = new DiagnosticStorage(legacyRoot); var legacyExport = Path.Combine(exportRoot, "legacy.log");
        legacyStore.Export(legacyId, legacyExport);
        check(File.ReadAllText(legacyExport).StartsWith(header) && !File.ReadAllText(legacyExport).Contains("record_version"), "old schema export preserves original records");
        refused = false; try { legacyStore.Save(legacyJob); } catch (InvalidDataException) { refused = true; }
        check(refused && File.ReadAllBytes(Path.Combine(legacyRoot, legacyId + ".log")).SequenceEqual(legacyBytes), "v3 records cannot be appended to legacy stream");
        var broken = Path.Combine(temp, "disk-error"); File.WriteAllText(broken, "occupied");
        using (var failure = new DiagnosticService(broken)) { failure.Configure(new(true, ConsentVersion: DiagnosticOptions.CurrentConsent), "", "", 0); await Task.Delay(250); check(failure.Status.Enabled, "disk failure does not break service construction or configuration"); }
        var serviceRoot = Path.Combine(temp, "diagnostic-lifecycle");
        using (var service = new DiagnosticService(serviceRoot))
        {
            service.Configure(new(true, "connection", DiagnosticOptions.CurrentConsent), "", new string('a', 64), 73); await Task.Delay(250);
            service.Event("login_started"); service.Event("login_error", 42, -1);
            await Task.Delay(400);
            service.Configure(new(false), "", "", 0); await Task.Delay(500);
            check(!service.Status.Enabled, "disable stops capture");
            var timer = Stopwatch.StartNew();
            for (var i = 0; i < 2000; i++) service.Event("operation_error", number: -1);
            check(timer.ElapsedMilliseconds < 1000, "bounded event saturation never blocks login caller");
        }
        var saved = new DiagnosticStorage(Path.Combine(serviceRoot, "diagnostics", "logs")).List();
        check(saved.Length >= 1 && saved.All(c => c.Categories.SequenceEqual(new[] { "basic" })), "prelaunch login failure exportable without game");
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
                    var exported = await service.Export(id, Path.Combine(temp, id + ".log")); VerifyLog(exported.Path, check);
                    var rows = File.ReadAllLines(exported.Path).Skip(1).SkipLast(1).Select(l => JsonSerializer.Deserialize(l, DiagnosticJson.Default.DiagnosticRecord)!);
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
                foreach (var id in ids) { var exported = await recovered.Export(id, Path.Combine(temp, "recovered-" + id + ".log")); VerifyLog(exported.Path, check); }
            }
        } finally { foreach (var p in new[] { a, b }) if (!p.HasExited) { p.StandardInput.WriteLine("exit"); await p.WaitForExitAsync(); } }
    }
    internal static void ProcessChild()
    {
        Console.WriteLine("ready"); Console.ReadLine(); Environment.Exit(259);
    }
}
