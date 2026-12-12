using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using System.Threading.Channels;
using Dnf90.Launcher.Diagnostics;

internal static class DiagnosticWriterChecks
{
    // Control the existing mailboxes without adding a production-only test API.
    // All jobs still run through WriteLoop, real ZIP storage and public Export.
    private static T Mailbox<T>(DiagnosticService service, string name) =>
        (T)typeof(DiagnosticService).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(service)!;

    private static DiagnosticSave Snapshot(string id, bool terminal, bool sameSequence = false)
    {
        var job = DiagnosticChecks.Job(id);
        var journal = new DiagnosticJournal();
        void Add(int sequence, string reason, string type = "event") => journal.Add(new(sequence,
            DateTime.Parse(job.StartedUtc).ToUniversalTime().AddMilliseconds(sequence).ToString("O"), sequence,
            type, "fixture", id, 0, "ok", [], reason));
        Add(1, "session_start", "identity");
        if (terminal || sameSequence) { Add(2, "native_exception", "exception"); Add(3, "process_exited"); }
        var sequence = terminal || sameSequence ? 3 : 1;
        var ended = terminal ? "2026-10-20T06:00:02.0000000Z" : "2026-10-20T06:00:01.0000000Z";
        var summary = job.Summary with { EndReason = terminal ? "process_exited" : "recording",
            Integrity = new(id, id, null, null, 1, sequence, job.StartedUtc, ended) };
        return job with { Summary = summary, Lines = [], EndedUtc = ended,
            Archive = journal.Snapshot(new(summary, job.StartedUtc, ended, sequence, sequence, journal.EventBytes, 6)) };
    }

    internal static async Task Run(string temp, Action<bool, string> check)
    {
        await ConsentReason(temp, check);
        await CorruptArchive(temp, check);
        await RetryOrdering(temp, check, sameSequence: false, expireRetry: true);
        await RetryOrdering(temp, check, sameSequence: true, expireRetry: true);
        await RetryOrdering(temp, check, sameSequence: true, expireRetry: false);
    }

    private static async Task ConsentReason(string temp, Action<bool,string> check)
    {
        if(!OperatingSystem.IsWindows())return;
        var client=Path.Combine(temp,"consent-reason-client");Directory.CreateDirectory(client);
        foreach(var file in Directory.GetFiles(AppContext.BaseDirectory))File.Copy(file,Path.Combine(client,Path.GetFileName(file)));
        var executable=Path.Combine(client,"DNF.exe");File.Copy(Environment.ProcessPath!,executable);
        foreach(var consent in new[]{0,DiagnosticOptions.CurrentConsent}) {
            using var child=Process.Start(new ProcessStartInfo(executable){UseShellExecute=false,RedirectStandardInput=true,RedirectStandardOutput=true,CreateNoWindow=true,ArgumentList={"--diagnostic-process-child"}})!;
            try {
                _=await child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5));
                using var service=new DiagnosticService(Path.Combine(temp,"consent-reason-"+consent));
                service.Configure(new(true,ConsentVersion:consent),client,"",0);service.Track(child,executable);
                var deadline=Environment.TickCount64+10000;
                while(!service.Status.Instances.Any(i=>i.Pid==child.Id&&i.Selected)||service.Status.Clips.Length==0) {
                    if(Environment.TickCount64>deadline)throw new TimeoutException("consent fixture process binding");
                    await Task.Delay(50);
                }
                var id=service.Status.Instances.Single(i=>i.Pid==child.Id).Id;
                var exported=await service.Export(id,Path.Combine(temp,"consent-reason-"+consent+".zip")).WaitAsync(TimeSpan.FromSeconds(5));
                using var manifest=JsonDocument.Parse(DiagnosticChecks.Entry(exported.Path,"manifest.json"));
                DiagnosticContextPolicy.CheckJson(manifest.RootElement);
                var reason=manifest.RootElement.GetProperty("summary").GetProperty("context").GetProperty("reason").GetString();
                check(reason==(consent==0?"consent_not_granted":"launch_binding_unavailable"), "real bound process ZIP distinguishes absent consent from absent login binding: "+consent);
            } finally {
                if(!child.HasExited){child.StandardInput.WriteLine("exit");try{await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));}catch(TimeoutException){child.Kill();await child.WaitForExitAsync();}}
            }
        }
    }
    private static async Task CorruptArchive(string temp, Action<bool, string> check)
    {
        var root = Path.Combine(temp, "writer-corrupt"); var logs = Path.Combine(root, "diagnostics", "logs");
        Directory.CreateDirectory(logs);
        var brokenId = Guid.NewGuid().ToString("N"); var healthyId = Guid.NewGuid().ToString("N");
        var brokenPath = Path.Combine(logs, brokenId + ".zip"); byte[] broken = [1, 2, 3];
        File.WriteAllBytes(brokenPath, broken);
        using var service = new DiagnosticService(root);
        var queue = Mailbox<Channel<DiagnosticSave>>(service, "saves");
        await queue.Writer.WriteAsync(Snapshot(healthyId, false));
        var target = Path.Combine(temp, "writer-corrupt-healthy.zip");
        var exported = await service.Export(healthyId, target).WaitAsync(TimeSpan.FromSeconds(5));
        check(DiagnosticChecks.Rows(exported.Path).Single().SessionId == healthyId,
            "preexisting corrupt GUID ZIP does not block another session save and export");

        await queue.Writer.WriteAsync(Snapshot(brokenId, true));
        var rejected = false; var brokenTarget = Path.Combine(temp, "writer-corrupt-rejected.zip");
        File.WriteAllText(brokenTarget, "preserve destination");
        try { await service.Export(brokenId, brokenTarget).WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (IOException) { rejected = true; }
        check(rejected && File.ReadAllText(brokenTarget) == "preserve destination",
            "current-session corrupt archive notifies export waiter and preserves destination");

        await queue.Writer.WriteAsync(Snapshot(healthyId, true));
        exported = await service.Export(healthyId, target).WaitAsync(TimeSpan.FromSeconds(5));
        check(DiagnosticChecks.Rows(exported.Path).Any(x => x.Reason == "process_exited"),
            "writer keeps saving and exporting healthy session while corrupt session awaits retry");
        check(File.ReadAllBytes(brokenPath).SequenceEqual(broken), "corrupt ZIP original survives indexing, save failure and export");
    }

    private static async Task RetryOrdering(string temp, Action<bool, string> check, bool sameSequence, bool expireRetry)
    {
        var label = $"{sameSequence}-{expireRetry}";
        var root = Path.Combine(temp, "writer-retry-" + label);
        var storage = new DiagnosticStorage(Path.Combine(root, "diagnostics", "logs"));
        var a = Guid.NewGuid().ToString("N"); var b = Guid.NewGuid().ToString("N");
        var final = Snapshot(a, true); var older = Snapshot(a, false, sameSequence);
        var slowEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        Channel<DiagnosticSave>? queue = null; var attempts = 0;
        using var service = new DiagnosticService(root, job => {
            if (job.Summary.SessionId == a && Interlocked.Increment(ref attempts) == 1) {
                // The final mailbox runs first; ordinary B then stale A remain queued.
                if (!queue!.Writer.TryWrite(Snapshot(b, false)) || !queue.Writer.TryWrite(older))
                    throw new InvalidOperationException("fixture queue unexpectedly full");
                throw new IOException("controlled final snapshot failure");
            }
            if (job.Summary.SessionId == b) {
                slowEntered.TrySetResult();
                if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("fixture slow write not released");
            }
            storage.Save(job);
        });
        queue = Mailbox<Channel<DiagnosticSave>>(service, "saves");
        var terminals = Mailbox<ConcurrentDictionary<string, DiagnosticSave>>(service, "terminalSaves");
        try {
            terminals[a] = final;
            await slowEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (expireRetry) await Task.Delay(1100);
            release.Set();
            // A is detached: Export must not create a fresh snapshot that masks a lost retry.
            var target = Path.Combine(temp, "writer-retry-" + label + ".zip");
            DiagnosticExport? exported = null;
            var deadline = Environment.TickCount64 + 5000;
            while (exported is null) {
                try { exported = await service.Export(a, target).WaitAsync(TimeSpan.FromSeconds(5)); }
                catch (IOException) when (Environment.TickCount64 < deadline) { await Task.Delay(50); }
            }
            var rows = DiagnosticChecks.Rows(exported.Path);
            var index = JsonSerializer.Deserialize(DiagnosticChecks.Entry(exported.Path, "manifest.json"), DiagnosticJson.Default.DiagnosticLogIndex)!;
            check(rows.Any(x => x.Reason == "process_exited") && rows.Any(x => x.Reason == "native_exception") &&
                index.LastSequence == 3 && index.Summary.Integrity!.LastEventSeq == 3,
                "retry preserves final exit, exception and sequence after stale ordinary snapshot: " + label);
            check(index.EndedUtc == final.EndedUtc && index.Summary.EndReason == "process_exited" && attempts == 2,
                "retry selects latest coverage time and clears only covered pending version: " + label);
            check(index.Summary.Integrity!.DiskWriteFailures > 0, "retried terminal ZIP reports disk failure: " + label);
        } finally { release.Set(); }
    }
}
