using System.Diagnostics;
using System.Text.Json;
using Dnf90.Launcher.Diagnostics;

internal static class DoctorChecks
{
    internal static async Task Run(string temp, Action<bool, string> check)
    {
        var sid = Guid.NewGuid().ToString("N"); var journal = new DiagnosticJournal();
        DiagnosticRecord Row(long seq, string reason, string type = "event") => new(seq, DateTime.UtcNow.ToString("O"), seq * 10,
            type, "fixture", sid, 0, "ok", Enumerable.Range(0, 20).ToDictionary(x => "metric_" + x, x => new DiagnosticField(seq + x)), reason);
        journal.Add(Row(1, "session_start", "identity"));
        for (var i = 2; i < 1600; i++) journal.Add(Row(i, "storm"));
        for (var i = 1600; i < 2000; i++) journal.Add(Row(i, "performance", "performance") with {
            Fields = new[] { "cpu_pct", "ws_mb", "private_mb", "vm_mb", "sys_commit_pct", "hung" }.ToDictionary(k => k, _ => new DiagnosticField(0)) });
        journal.Add(Row(2000, "process_exited")); journal.Add(Row(2001, "native_exception", "exception"));
        var job = DiagnosticChecks.Job(sid) with { Lines = [] };
        var integrity = new DiagnosticIntegrity(sid, sid, 42, job.StartedUtc, 1, 2001, job.StartedUtc, job.EndedUtc,
            "degraded_overflow", Tier1EvictedMiddle: journal.EvictedMiddle, CriticalEventsLost: journal.CriticalLost, BudgetBytesUsed: journal.EventBytes);
        var index = new DiagnosticLogIndex(job.Summary with { Integrity = integrity }, job.StartedUtc, job.EndedUtc, 2001, 20010, journal.EventBytes, 6);
        var archive = journal.Snapshot(index);
        check(archive.Head.Any(x => x.Sequence == 1) && archive.Tail.Any(x => x.Reason == "process_exited") && archive.Tail.Any(x => x.Reason == "native_exception"), "full middle/telemetry storms preserve startup, final exit and crash partitions");
        check(journal.EvictedMiddle > 0 && journal.EventBytes <= 512 * 1024 && journal.PerformanceBytes <= 128 * 1024 && journal.EvictedTelemetry > 0, "full-budget stress has measured bounded eviction");
        var storage = new DiagnosticStorage(Path.Combine(temp, "doctor-stress")); storage.Save(job with { Archive = archive });
        var target = Path.Combine(temp, "stress.zip"); storage.Export(sid, target); DiagnosticChecks.VerifyLog(target, check);
        check(DiagnosticChecks.Entry(target, "events.jsonl").Contains("trace_gap"), "eviction emits explicit bounded gap record");
        var analyzerStart = new ProcessStartInfo("python") { UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            ArgumentList = { Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../scripts/analyze_diagnostics.py")), target } };
        analyzerStart.Environment["PYTHONIOENCODING"] = "utf-8";
        using (var analyzer = Process.Start(analyzerStart)!) {
            var output = analyzer.StandardOutput.ReadToEndAsync(); var errors = analyzer.StandardError.ReadToEndAsync();
            await analyzer.WaitForExitAsync(); await output;
            check(analyzer.ExitCode == 0, "full-budget ZIP passes independent analyzer: " + await errors);
        }
        for (var i = 2002; i < 2400; i++) journal.Add(Row(i, "native_exception", "exception"));
        check(journal.CriticalLost > 0 && journal.Rows().Any(x => x.Sequence == 2399), "terminal partition overflow retains newest evidence and reports critical loss");
        var fold = new DiagnosticJournal();
        for (var i = 1; i <= 50; i++) fold.Add(Row(i, "server_context_unavailable") with { Fields = [], MonotonicMs = i * 10, ReadMs = i });
        check(fold.Rows().Length == 1 && fold.Collapsed == 49 && fold.Rows()[0].LastSequence == 50 && fold.Rows()[0].FirstUtc is not null, "repeated failures fold within five seconds with count and coverage");
        fold.Add(Row(51, "server_context_unavailable") with { Fields = [], MonotonicMs = 6000 });
        check(fold.Rows().Length == 2, "folding never crosses five-second window");
        var perf = new DiagnosticTelemetry();
        Dictionary<string, DiagnosticField> Raw(double cpu, double vm, bool hung) => new() { ["cpu_total_ms"] = new(cpu), ["virtual_size_bytes"] = new(vm * 1048576), ["working_set_bytes"] = new(10 * 1048576), ["private_bytes"] = new(11 * 1048576), ["window_responsive"] = new(hung ? 0 : 1), ["system_commit_total_bytes"] = new(25), ["system_commit_limit_bytes"] = new(100) };
        _ = perf.Sample(Raw(0, 100, false), 0); check(perf.IntervalMs == 10000, "normal performance cadence is ten seconds");
        var telemetry = perf.Sample(Raw(5000, 3300, false), 10000);
        check(perf.IntervalMs == 2000 && telemetry["vm_mb"].Value == 3300 && telemetry["sys_commit_pct"].Value == 25 && telemetry["cpu_pct"].Value > 0, "high VM triggers two-second burst with normalized counters");
        _ = perf.Sample(Raw(6000, 100, false), 24000); check(perf.IntervalMs == 2000, "burst lasts fifteen seconds");
        _ = perf.Sample(Raw(7000, 100, false), 26000); check(perf.IntervalMs == 10000, "healthy sample after burst restores normal cadence");
        _ = perf.Sample(Raw(8000, 100, true), 30000); check(perf.IntervalMs == 2000, "hung window independently triggers burst");
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var sanitized = DiagnosticPrivacy.Text(home + "\\game bearer example-secret ticket=example-secret");
        check(sanitized.Contains("%USERPROFILE%") && !sanitized.Contains("example-secret"), "profile paths fold and credential-shaped text is redacted");
        await SlowDisk(temp, check);
    }
    private static async Task SlowDisk(string temp, Action<bool, string> check)
    {
        using var entered = new ManualResetEventSlim(); using var release = new ManualResetEventSlim();
        var service = new DiagnosticService(Path.Combine(temp, "slow-disk"), _ => { entered.Set(); release.Wait(TimeSpan.FromSeconds(10)); });
        service.Configure(new(true, ConsentVersion: DiagnosticOptions.CurrentConsent), "", "", 0); service.Event("login_error");
        check(entered.Wait(5000), "controlled slow disk reached actual background save path");
        var timer = Stopwatch.StartNew(); for (var i = 0; i < 3000; i++) service.Event("operation_error", number: i);
        check(timer.ElapsedMilliseconds < 1000, "slow disk plus saturated event queues never blocks producer");
        timer.Restart(); service.Dispose(); check(timer.ElapsedMilliseconds < 2500, "slow filesystem cannot hang launcher disposal");
        release.Set(); await Task.Delay(200);
        var root = Path.Combine(temp, "full-disk"); var storage = new DiagnosticStorage(Path.Combine(root, "diagnostics", "logs")); var failures = 0;
        using var retry = new DiagnosticService(root, job => { if (Interlocked.Increment(ref failures) == 1) throw new IOException("disk_full", unchecked((int)0x80070070)); storage.Save(job); });
        retry.Configure(new(true, ConsentVersion: DiagnosticOptions.CurrentConsent), "", "", 0); retry.Event("login_error");
        var wait = Stopwatch.StartNew(); while (retry.Status.Clips.Length == 0 && wait.ElapsedMilliseconds < 6000) await Task.Delay(50);
        check(retry.Status.Clips.Length == 1 && failures >= 2, "disk-full write retries on background worker");
        var exported = await retry.Export(retry.Status.Clips[0].SessionId, Path.Combine(temp, "disk-recovered.zip"));
        using var json = JsonDocument.Parse(DiagnosticChecks.Entry(exported.Path, "integrity.json"));
        check(json.RootElement.GetProperty("disk_write_failures").GetInt64() > 0 && json.RootElement.GetProperty("completion_status").GetString() == "degraded_disk_error", "recovered disk export reports write failure and degraded coverage");
    }
}
