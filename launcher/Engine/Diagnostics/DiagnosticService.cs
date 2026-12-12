using System.Diagnostics;
using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;

namespace Dnf90.Launcher.Diagnostics;

internal sealed class DiagnosticSession(ReadOnlyGameProcess? process, string pvfHash, long publication)
{
    public readonly ReadOnlyGameProcess? Process = process;
    public readonly string PvfHash = pvfHash;
    public readonly long Publication = publication;
    public readonly string Id = process?.Identity.Id ?? Guid.NewGuid().ToString("N");
    public readonly DiagnosticJournal Journal = new();
    public readonly DiagnosticTelemetry Telemetry = new();
    public GameSocketTracker? Sockets;
    public double NextSockets;
    public long DiskFailures;
    public long LastQueuedSequence = -1;
    public DiagnosticObserverClient? Observer;
    public DiagnosticContextFeed? ContextFeed;
    public string CrashStatus = "starting";
    public double ExitObserved;
    public bool HasExceptions;
    public bool CriticalPending;
    public long Sequence, Errors, Dropped;
    public long LoginAttempt;
    public double NextBasic, NextFlush, TimeOffset;
    public int Interval = 10000;
    public bool Truncated;
    public string StartedUtc = process is null ? DateTime.UtcNow.ToString("O") : DateTime.FromFileTimeUtc(process.Identity.Created).ToString("O");
    public string Phase = "basic";
    public string EndReason = "recording";
    public readonly HashSet<string> Missing = [];
}

internal sealed class DiagnosticService : IDisposable
{
    private readonly string root;
    private readonly DiagnosticStorage storage;
    private readonly Action<DiagnosticSave> save;
    private readonly ConcurrentDictionary<string, DiagnosticSave> terminalSaves = new();
    private long commandDropped, criticalCommandDropped, diskWriteFailures;

    private readonly CancellationTokenSource lifetime = new();
    private readonly Stopwatch clock = Stopwatch.StartNew();
    private readonly Channel<Action> commands = Channel.CreateBounded<Action>(new BoundedChannelOptions(64) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });
    // Two pending immutable snapshots plus one writer; each has 512 + 128 KiB tracks.
    private readonly Channel<DiagnosticSave> saves = Channel.CreateBounded<DiagnosticSave>(new BoundedChannelOptions(2) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });
    private readonly List<DiagnosticSession> sessions = [];
    private readonly Dictionary<string, ReadOnlyGameProcess> candidates = [];
    private readonly Dictionary<int, ProcessIdentity> managed = [];
    private readonly Dictionary<int, long> pendingStarts = [];
    private readonly Dictionary<long, DiagnosticSession> launchAttempts = [];
    private readonly Dictionary<int, double> retryAfter = [];
    private readonly Task worker, writer;
    private readonly Task notifications;
    private DiagnosticOptions options = new();
    private string clientDirectory = "", pvfHash = "";
    private ServerS5A3.ClientProfileSpec clientSpec = ServerS5A3.ClientProfileSpec.Resolve(null);
    private long publication;
    private volatile bool closing;
    private DiagnosticSession? launcher;
    private volatile DiagnosticClip[] clips = [];
    private Task<(ReadOnlyGameProcess Process, long Attempt, DiagnosticArchive? Archive, DiagnosticObserverClient? Observer)>? binding;
    private long attempt;
    private int exporting;
    private int bindingPid;
    private DiagnosticObserverClient? bindingObserver;
    private ProcessIdentity[]? registryToWrite;
    private string error = "";
    private bool writeFailed;
    private volatile DiagnosticStatus status = new(false, "off", "已关闭", [], []);
    public DiagnosticStatus Status => status;
    public event Action? Changed;
    public DiagnosticService(string stateRoot, Action<DiagnosticSave>? saveOverride = null)
    {
        root = Path.Combine(stateRoot, "diagnostics"); storage = new(Path.Combine(root, "logs"));
        save = saveOverride ?? storage.Save;
        LoadRegistry();
        Publish();
        writer = Task.Run(WriteLoop); worker = Task.Run(Loop);
        notifications = Task.Run(NotifyLoop);
    }
    private void LoadRegistry()
    {
        var path = Path.Combine(root, "processes.json");
        try
        {
            SafeFiles.NoLinks(path);
            if (!File.Exists(path) || new FileInfo(path).Length > 16384) return;
            foreach (var p in JsonSerializer.Deserialize(File.ReadAllBytes(path), DiagnosticJson.Default.ProcessIdentityArray) ?? []) if (managed.Count < 2) managed[p.Pid] = p with { Path = p.Path.Replace("%USERPROFILE%", Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), StringComparison.Ordinal) };
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { }
    }
    private void SaveRegistry()
    {
        Interlocked.Exchange(ref registryToWrite, managed.Values.Take(2).Select(p => p with { Path = DiagnosticPrivacy.Text(p.Path) }).ToArray());
    }
    private Task Send(Action action)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (closing) return Task.FromException(new InvalidOperationException("诊断已结束。"));
        if (!commands.Writer.TryWrite(() => { try { action(); completion.SetResult(); } catch (Exception e) { completion.SetException(e); } })) throw new InvalidOperationException("诊断操作正在排队，请稍后重试。");
        return completion.Task;
    }
    // Integration events are best effort and never throw into login/update paths.
    private void Post(Action action, bool critical = false)
    {
        if (!closing && !commands.Writer.TryWrite(() => { try { action(); } catch (Exception) { error = "diagnostic_command_failed"; } }))
        { Interlocked.Increment(ref commandDropped); if (critical) Interlocked.Increment(ref criticalCommandDropped); error = "command_queue_full"; }
    }
    public void Configure(
        DiagnosticOptions value,
        string directory,
        string pvf,
        long sequence,
        ServerS5A3.PlayerProfile? profile = null,
        string? contentVersion = null,
        string? sourceId = null)
    {
        Post(() => {
            if (options.Enabled && (!value.Enabled || directory != clientDirectory)) EndAll(value.Enabled ? "client_directory_changed" : "diagnostics_disabled");
            clientSpec = profile?.ClientSpec ?? ServerS5A3.ClientProfileSpec.Resolve(null);
            options = value with { ProblemType = "auto" }; clientDirectory = directory; pvfHash = pvf; publication = sequence;
            if (value.Enabled && launcher is null) { launcher = new(null, pvf, sequence); Record(launcher, "identity", "launcher", new() { ["publication_sequence"] = new(sequence) }, "ok", 0, "diagnostics_enabled"); }
            Publish();
        });
    }
    public void RecordHttpTrace(ServerS5A3.HttpTraceSample sample) => Event("http_response", sample.DurationMs, sample.HttpStatus);
    public void Track(Process game, string executable, string handoffMode = "direct_child")
    {
        try {
            var pid = game.Id; var created = game.StartTime.ToUniversalTime().ToFileTimeUtc();
            Post(() => {
                using var identity = new ReadOnlyGameProcess(pid, executable, created);
                managed[pid] = identity.Identity;
                pendingStarts[pid] = attempt;
                if (managed.Count > 2) { var old = managed.Keys.First(k => k != pid); managed.Remove(old); pendingStarts.Remove(old); }
                SaveRegistry();
                if (options.Enabled && binding is null) StartBinding(new(pid, executable, created, identity.Identity.Id), attempt);
                Publish();
            }, critical: true);
        } catch (Exception) { Interlocked.Increment(ref criticalCommandDropped); error = "process_tracking_failed"; }
    }
    public void Failure(string code, Exception exception) => Event(code, number: exception.HResult, exception: exception);
    public void LoginContext(ServerS5A3.PlayerProfile profile, string correlation, ServerS5A3.DiagnosticGrant? grant)
    {
        Post(() => {
            if (!options.Enabled || launcher is null) return;
            var feed = new DiagnosticContextFeed(correlation, grant is null ? "server_not_provided" : "awaiting_server");
            launcher.ContextFeed = feed;
            if (grant is null) { Record(launcher, "event", "server", new() { ["attempt"] = new(launcher.LoginAttempt) }, "partial", 0, "server_context_unavailable"); return; }
            feed.Start(profile, grant, (kind, context) => Post(() => {
                if (!options.Enabled) return;
                var targets = sessions.Where(s => ReferenceEquals(s.ContextFeed, feed)).ToArray();
                if (targets.Length == 0 && launcher is not null && ReferenceEquals(launcher.ContextFeed, feed)) targets = [launcher];
                foreach (var s in targets) {
                    var serverEvent = kind is "context_changed" or "connection_changed" or "character_changed" or "settlement_changed" or "business_disconnect";
                    Record(s, "event", "server", new() { ["attempt"] = new(s.LoginAttempt) }, context.Status == "current" ? "ok" : "partial", 0, kind, observedUtc: serverEvent ? context.ObservedAt : null, context: context);
                    if (kind == "business_disconnect") s.CriticalPending = true;
                }
            }, critical: kind == "business_disconnect"));
        });
    }
    internal static Dictionary<string, DiagnosticField> TransferFields(DownloadSummary summary)
    {
        var file = Path.GetFileName(summary.File.Replace('\\', '/'));
        if (!System.Text.RegularExpressions.Regex.IsMatch(file, "^[a-zA-Z0-9_.-]{1,120}$")) file = "resource";
        var host = summary.ProviderHost;
        if (host.Length > 253 || !System.Text.RegularExpressions.Regex.IsMatch(host, "^[a-zA-Z0-9.-]+$") || System.Net.IPAddress.TryParse(host, out _)) host = "";
        return new() {
            ["file"] = new(null, Reason: file),
            ["provider_slot"] = new(null, Reason: summary.ProviderSlot is "primary" or "backup" or "direct" ? summary.ProviderSlot : "unknown"),
            ["provider_host"] = new(null, Reason: host),
            ["chunked"] = new(summary.Chunked ? 1 : 0),
            ["avg_kbps"] = new(Math.Max(0, summary.AverageKbps)),
            ["slow_switches"] = new(Math.Clamp(summary.SlowSwitches, 0, 20)),
            ["retries"] = new(Math.Clamp(summary.Retries, 0, 20)),
            ["status"] = new(null, Reason: summary.Status is "complete" or "cancelled" or "timeout" ? summary.Status : "failed")
        };
    }
    internal void DownloadTransfer(DownloadSummary summary)
    {
        var fields = TransferFields(summary); // Project before queueing; signed URLs never enter the diagnostic mailbox.
        Post(() => {
            if (!options.Enabled || launcher is null) return;
            Record(launcher, "event", "launcher", fields, "ok", 0, "download_transfer");
        });
    }
    public void Event(string code, double durationMs = 0, double? number = null, Exception? exception = null)
    {
        if (!EventCodes.Contains(code)) return;
        Post(() => {
            if (!options.Enabled || launcher is null) return;
            var evidence = exception is null ? null : DiagnosticFailure.Capture(exception);
            if (code == "login_started") {
                if (launcher.ContextFeed is { } prior && !sessions.Any(s => ReferenceEquals(s.ContextFeed, prior))) prior.Dispose();
                attempt++;
                var earlier = launcher.Journal.Rows();
                launcher = new(null, pvfHash, publication) { LoginAttempt = attempt };
                launchAttempts[attempt] = launcher;
                foreach (var old in launchAttempts.Keys.Order().Take(Math.Max(0, launchAttempts.Count - 2)).ToArray()) launchAttempts.Remove(old);
                foreach (var record in earlier) {
                    if (record.Reason is "metadata_verified" or "update_complete" or "update_error" or "download_transfer") {
                        var fields = new Dictionary<string, DiagnosticField>(record.Fields) { ["attempt"] = new(attempt) };
                        Record(launcher, record.Type, record.Module, fields, record.Quality, record.ReadMs, record.Reason, observedTime: record.MonotonicMs, observedUtc: record.Utc, evidence: record.Evidence);
                    }
                }
            }
            Record(launcher, "event", "launcher", new() { ["duration_ms"] = new(durationMs), ["attempt"] = new(attempt), ["value"] = number is null ? new(null, "not_applicable") : new(number) }, "ok", 0, code, evidence: evidence);
            foreach (var s in sessions.Where(s => attempt > 0 && s.LoginAttempt == attempt)) {
                Record(s, "event", "launcher", new() { ["duration_ms"] = new(durationMs), ["attempt"] = new(attempt), ["value"] = number is null ? new(null, "not_applicable") : new(number) }, "ok", 0, code, evidence: evidence);
            }
            if (code is "login_error" or "update_error" or "operation_error" && !sessions.Any(s => s.LoginAttempt == attempt)) {
                Flush(launcher, code);
                if (code == "login_error") launcher.ContextFeed?.Dispose();
            }
        }, critical: code is "login_error" or "update_error" or "operation_error" or "process_started");
    }
    private static readonly HashSet<string> EventCodes = ["http_response", "metadata_verified", "update_complete", "update_error", "login_started", "client_verified", "channel_verified", "account_http_response", "account_verified", "process_started", "login_error", "operation_error"];
    public Task Elevate(string id) => Send(() => {
        var s = sessions.SingleOrDefault(s => s.Id == id);
        if (!options.Enabled || !options.HasConsent || s?.Process is null || s.CrashStatus is not ("disabled" or "access_denied" or "elevation_cancelled")) throw new InvalidOperationException("此启动无需提升诊断权限。");
        s.Observer?.Dispose(); s.CrashStatus = "elevating";
        s.Observer = new(s.Process.Identity, true, attachDebugger: true); Publish();
    });
    private void Observe(DiagnosticSession s, bool allowRestart = true)
    {
        while (s.Observer?.Take(out var message) == true && message is not null) {
            if (message.Kind == "crash_ready") s.CrashStatus = "recording";
            else if (message.Kind == "crash_debugger_disabled") s.CrashStatus = "disabled";
            else if (message.Kind is "access_denied" or "elevation_cancelled" or "attach_failed" or "observer_failed" or "observer_timeout" or "platform_unsupported") s.CrashStatus = message.Kind;
            else if (message.Kind == "observer_disconnected" && s.CrashStatus is "recording" or "starting") s.CrashStatus = "observer_disconnected";
            else if (message.Kind == "observer_stopped" && s.CrashStatus == "recording") s.CrashStatus = "stopped";
            if (message.Kind == "native_exception") s.HasExceptions = true;
            if (message.Kind == "native_exception") s.CriticalPending = true;
            if (message.Kind == "observer_dropped") s.Dropped += (long)(message.Fields.GetValueOrDefault("count")?.Value ?? 0);
            Record(s, message.Kind == "native_exception" ? "exception" : "event", "observer", message.Fields,
                message.Kind == "native_exception" ? "partial" : "ok", 0, message.Kind, evidence: message.Evidence);
            if (message.Kind == "elevation_cancelled" && allowRestart && !closing) { s.Observer.Dispose(); s.Observer = new(s.Process!.Identity, false, ShouldAttachCrashDebugger()); break; }
        }
    }
    private bool ShouldAttachCrashDebugger() =>
        options.AttachCrashDebugger || Environment.GetEnvironmentVariable("PURPLEMAGIC_ATTACH_CRASH_DEBUGGER") == "1";
    public async Task<DiagnosticExport> Export(string sessionId, string target, Doctor.DoctorReport? doctor = null)
    {
        if (Interlocked.CompareExchange(ref exporting, 1, 0) != 0) throw new InvalidOperationException("正在导出，请稍候。");
        try {
            // Explicit export waits on I/O from its own async caller, never the monitoring loop.
            DiagnosticSave? exportJob = null;
            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await Send(() => {
                var active = sessions.SingleOrDefault(s => s.Id == sessionId) ?? (launcher?.Id == sessionId ? launcher : null);
                if (active is not null) exportJob = Snapshot(active, active.EndReason);
            });
            if (exportJob is not null) await saves.Writer.WriteAsync(exportJob);
            await saves.Writer.WriteAsync(new(new(sessionId, sessionId, "", "", 0, "", "barrier", 0, 0, 0, 0, false, [], [], 0), [], "", "") { Completion = completion });
            await completion.Task;
            return await Task.Run(() => storage.Export(sessionId, target, doctor, clientSpec.IsS5A9 ? NativeClientLog.Summary(clientDirectory) : null));
        } finally { Volatile.Write(ref exporting, 0); }
    }
    private void StartBinding(ReadOnlyGameProcess process, long loginAttempt)
    {
        if (closing) { process.Dispose(); return; }
        bindingPid = process.Identity.Pid;
        // Attach before full EXE/PVF hashing so early crashes are not lost while hashing.
        var observer = bindingObserver = options.HasConsent && options.Enabled && ShouldAttachCrashDebugger() ? new DiagnosticObserverClient(process.Identity, false, ShouldAttachCrashDebugger()) : null;
        binding = Task.Run(async () => {
            try {
                process.VerifyImage();
                var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var id = process.Identity.Id;
                await saves.Writer.WriteAsync(new(new(id, id, "", "", 0, "", "resume_barrier", 0, 0, 0, 0, false, [], [], 0), [], "", "") { Completion = ready });
                await ready.Task;
                var archive = storage.ReadArchive(id);
                return (process, loginAttempt, archive, observer);
            } catch { observer?.Dispose(); process.Dispose(); throw; }
        });
    }
    private void Attach(ReadOnlyGameProcess process, long loginAttempt, DiagnosticArchive? archive, DiagnosticObserverClient? observer)
    {
        if (sessions.Any(s => s.Process!.Identity.Pid == process.Identity.Pid && s.Process!.Identity.Created == process.Identity.Created) || sessions.Count >= 2) { observer?.Dispose(); process.Dispose(); return; }
        try
        {
            var index = archive?.Index;
            if (pendingStarts.TryGetValue(process.Identity.Pid, out var trackedAttempt)) loginAttempt = trackedAttempt;
            var s = new DiagnosticSession(process, pvfHash, publication) { LoginAttempt = loginAttempt,
                Sequence = index?.LastSequence ?? 0, TimeOffset = Math.Max(0, (index?.LastTime ?? 0) - clock.Elapsed.TotalMilliseconds + 1),
                Errors = index?.Summary.Errors ?? 0, Dropped = index?.Summary.Dropped ?? 0,
                Truncated = index?.Summary.Truncated ?? false, Observer = observer, CrashStatus = observer is null ? "disabled" : "starting",
                Sockets = new(process.Identity.Pid, process.Identity.Created), DiskFailures = index?.Summary.Integrity?.DiskWriteFailures ?? 0 };
            if (archive is not null) s.Journal.Restore(archive);
            if (index is not null) {
                s.StartedUtc = index.StartedUtc;
                s.HasExceptions = index.Summary.Categories.Contains("native_exception");
            }
            pendingStarts.Remove(process.Identity.Pid);
            // Copy only this launch attempt, never another game's process records.
            if (launchAttempts.TryGetValue(loginAttempt, out var launch))
            {
                s.ContextFeed = launch.ContextFeed;
                foreach (var r in launch.Journal.Rows()) {
                    if (loginAttempt > 0 && r.Fields.GetValueOrDefault("attempt")?.Value == loginAttempt)
                        Record(s, r.Type, r.Module, r.Fields, r.Quality, r.ReadMs, r.Reason, observedTime: r.MonotonicMs, observedUtc: r.Utc, evidence: r.Evidence, context: r.Context);
                }
            }
            s.ContextFeed ??= new(s.Id, !options.HasConsent ? "consent_not_granted" : "launch_binding_unavailable");
            launchAttempts.Remove(loginAttempt);
            sessions.Add(s); managed[process.Identity.Pid] = process.Identity; SaveRegistry();
            var snap = s.ContextFeed.Snapshot();
            Record(s, "identity", "collector", new() {
                ["pid"] = new(process.Identity.Pid), ["created_unix_ms"] = new(new DateTimeOffset(DateTime.FromFileTimeUtc(process.Identity.Created)).ToUnixTimeMilliseconds()),
                ["windows_session"] = new(process.Identity.WindowsSession), ["publication_sequence"] = new(publication),
                ["server_events"] = snap.ReceivedAt is not null ? new(1) : new(null, "not_applicable", "awaiting_server_context") }, "ok", 0, "game_bound");
            if (index is null) Record(s, "event", "process", process.StaticImage(), "ok", 0, "image_properties");
            Flush(s, "recording");
        }
        catch (Exception e) when (e is IOException or InvalidOperationException or System.ComponentModel.Win32Exception or UnauthorizedAccessException or OverflowException) { observer?.Dispose(); retryAfter[process.Identity.Pid] = clock.Elapsed.TotalMilliseconds + 30000; process.Dispose(); error = "process_binding_failed"; }
    }
    private void Discover()
    {
        if (!OperatingSystem.IsWindows() || clientDirectory.Length == 0 || binding is not null) return;
        foreach (var id in retryAfter.Keys.Where(k => retryAfter[k] <= clock.Elapsed.TotalMilliseconds).ToArray()) retryAfter.Remove(id);
        var executable = Path.Combine(clientDirectory, clientSpec.ExecutableName);
        foreach (var row in candidates.ToArray())
            if (row.Value.Exited(out _)) { row.Value.Dispose(); candidates.Remove(row.Key); }
        foreach (var p in Process.GetProcessesByName(clientSpec.ProcessName))
        {
            using (p)
            {
                if (retryAfter.ContainsKey(p.Id) || sessions.Any(s => s.Process!.Identity.Pid == p.Id) || candidates.Values.Any(c => c.Identity.Pid == p.Id) || sessions.Count + candidates.Count >= 2) continue;
                try
                {
                    var known = managed.GetValueOrDefault(p.Id);
                    var read = new ReadOnlyGameProcess(p.Id, executable);
                    if (known is not null && known.Created == read.Identity.Created && known.WindowsSession == read.Identity.WindowsSession && known.Path.Equals(read.Identity.Path, StringComparison.OrdinalIgnoreCase))
                    {
                        if (pendingStarts.TryGetValue(p.Id, out var startedAttempt)) {
                            read.Dispose(); StartBinding(new(p.Id, executable, known.Created, known.Id), startedAttempt);
                        } else { read.Dispose(); StartBinding(new(p.Id, executable, known.Created, known.Id), 0); }
                        return;
                    }
                    candidates.Add(read.Identity.Id, read);
                }
                catch (Exception e) when (e is IOException or InvalidDataException or InvalidOperationException or System.ComponentModel.Win32Exception or UnauthorizedAccessException) { }
            }
        }
        if (candidates.Count > 0 && sessions.Count < 2) { var p = candidates.Values.First(); candidates.Remove(p.Identity.Id); StartBinding(p, 0); }
    }
    private void Record(DiagnosticSession s, string type, string module, Dictionary<string, DiagnosticField> fields, string quality, double readMs, string? reason = null, bool full = true, double? observedTime = null, string? observedUtc = null, DiagnosticEvidence? evidence = null, DiagnosticContext? context = null, SocketTransition? socket = null)
    {
        var now = (observedTime ?? clock.Elapsed.TotalMilliseconds) + s.TimeOffset;
        var sequence = Interlocked.Increment(ref s.Sequence);
        foreach (var (name, value) in fields)
            if (s.Missing.Count < 128 && value.Status is "unsupported" or "read_failed") s.Missing.Add(name + ":" + value.Status);
        var record = new DiagnosticRecord(sequence, observedUtc ?? DateTime.UtcNow.ToString("O"), now, type, module, s.Id, readMs, quality, fields, reason, Evidence: evidence,
            Context: type is "identity" or "event" or "exception" ? context ?? s.ContextFeed?.Snapshot() ?? DiagnosticContext.Unavailable(s.Id, "not_authenticated") : null, Socket: socket);
        s.Journal.Add(record);
        if (string.CompareOrdinal(record.Utc, s.StartedUtc) < 0) s.StartedUtc = record.Utc;
        if (quality is "partial" or "unstable" or "read_failed") s.Errors++;
    }
    private DiagnosticSave Snapshot(DiagnosticSession s, string reason)
    {
        var context = s.ContextFeed?.Snapshot() ?? DiagnosticContext.Unavailable(s.Id, "not_authenticated");
        var missing = s.Missing.ToList();
        if (context.Status != "current") missing.Add("server_context:" + context.Status + ":" + context.Reason);
        if (s.Process is null) missing.Add("no_game_process");
        else if (s.Process.PvfHash == "") missing.Add("pvf_hash_unavailable");
        var ended = DateTime.UtcNow.ToString("O");
        var journal = s.Journal;
        var dropped = s.Dropped + Interlocked.Read(ref commandDropped);
        var critical = journal.CriticalLost + Interlocked.Read(ref criticalCommandDropped);
        var disk = s.DiskFailures + Interlocked.Read(ref diskWriteFailures);
        var completion = disk > 0 ? "degraded_disk_error" : dropped + critical + journal.EvictedMiddle + journal.Truncated > 0 ? "degraded_overflow" :
            reason is "process_exited" or "login_error" or "update_error" or "operation_error" ? "complete" : "incomplete_active";
        var integrity = new DiagnosticIntegrity(s.Id, s.Id, s.Process?.Identity.Pid,
            s.Process is null ? null : DateTime.FromFileTimeUtc(s.Process.Identity.Created).ToString("O"), s.Sequence > 0 ? 1 : 0, s.Sequence,
            s.StartedUtc, ended, completion, dropped, journal.EvictedMiddle, critical, journal.Collapsed, journal.Truncated, disk, journal.EventBytes);
        var summary = new DiagnosticSummary(s.Id, s.Id, s.Process?.Hash ?? "", s.Process?.PvfHash ?? "", s.Publication, s.Process?.Version ?? "launcher",
            reason, 0, s.Errors, dropped, journal.EvictedMiddle, journal.Truncated > 0, missing.ToArray(),
            s.Process is null ? ["basic"] : s.HasExceptions ? ["basic", "performance", "native_exception"] : ["basic", "performance"], s.Interval,
            ServerEventsConnected: context.ReceivedAt is not null, ServerClockOffsetMs: context.Clock.OffsetMs, ServerClockUncertaintyMs: context.Clock.UncertaintyMs,
            CounterScope: "session_with_collector_queue_losses", CorrelationId: context.CorrelationId, ExpectedPvfSha256: s.PvfHash,
            ReleaseChannel: ServerS5A3.LauncherBuild.Flavor, Context: context, Integrity: integrity);
        var archive = journal.Snapshot(new(summary, s.StartedUtc, ended, s.Sequence, clock.Elapsed.TotalMilliseconds + s.TimeOffset, journal.EventBytes + journal.PerformanceBytes, 6));
        return new(summary, [], s.StartedUtc, ended) { Archive = archive, CriticalTail = s.CriticalPending };
    }
    private void Flush(DiagnosticSession s, string reason, bool wait = false)
    {
        s.EndReason = reason;
        if (reason == "recording" && s.LastQueuedSequence == s.Sequence && !s.CriticalPending) return;
        var job = Snapshot(s, reason);
        if (!saves.Writer.TryWrite(job)) {
            s.Dropped++; error = "writer_queue_full";
            // The fixed head/tail live in Journal even if a disk snapshot is dropped.
            // A bounded terminal mailbox preserves final snapshots after a session detaches.
            if (reason != "recording" || s.CriticalPending) {
                if (terminalSaves.ContainsKey(s.Id) || terminalSaves.Count < 5) terminalSaves[s.Id] = Snapshot(s, reason);
                else s.Journal.CriticalLost++;
            }
        } else { s.CriticalPending = false; s.LastQueuedSequence = s.Sequence; }
        s.NextFlush = clock.Elapsed.TotalMilliseconds + 1000;
    }
    private void Sample(DiagnosticSession s, double now)
    {
        Observe(s);
        if (s.Process is not null && s.Process.Exited(out var exit)) {
            if (s.ExitObserved == 0) s.ExitObserved = now;
            if (s.ContextFeed is not null && now - s.ExitObserved < 3000 || s.Observer is not null && !s.Observer.Completed && now - s.ExitObserved < 2000) return;
            Observe(s); s.CriticalPending = true; Record(s, "event", "process", new() { ["exit_code"] = new(exit) }, "ok", 0, "process_exited");
            Record(s, "event", "server", [], "ok", 0, "final_server_context"); End(s, "process_exited"); return;
        }
        if (now >= s.NextBasic)
        {
            var start = clock.Elapsed.TotalMilliseconds;
            if (s.Process is not null) {
                var perf = s.Telemetry.Sample(s.Process.Performance(), now); s.Interval = s.Telemetry.IntervalMs;
                Record(s, "performance", "process", perf, perf.Values.Any(f => f.Status == "read_failed") ? "partial" : "ok", clock.Elapsed.TotalMilliseconds - start);
            }
            s.NextBasic = now + s.Interval;
        }
        if (now >= s.NextSockets && s.Sockets is not null) {
            foreach (var change in s.Sockets.Poll()) Record(s, "event", "socket", [], "ok", 0, change.IsOpen ? "socket_open" : "socket_close", socket: change);
            s.NextSockets = now + 2000;
        }
        if (s.Process is not null && now >= s.NextFlush) Flush(s, "recording");
    }
    private void End(DiagnosticSession s, string reason)
    {
        if (reason == "collector_error" && s.Process is not null) retryAfter[s.Process.Identity.Pid] = clock.Elapsed.TotalMilliseconds + 30000;
        s.Observer?.Dispose(); Observe(s, allowRestart: false);
        if (reason != "process_exited") Record(s, "event", "collector", [], "ok", 0, reason);
        Flush(s, reason, wait: true); s.ContextFeed?.Dispose(); sessions.Remove(s); s.Process?.Dispose();
    }
    private void EndAll(string reason) { bindingObserver?.Dispose(); launcher?.ContextFeed?.Dispose(); launcher = null; foreach (var launch in launchAttempts.Values) launch.ContextFeed?.Dispose(); launchAttempts.Clear(); foreach (var s in sessions.ToArray()) End(s, reason); foreach (var p in candidates.Values) p.Dispose(); candidates.Clear(); }
    private async Task Loop()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(250));
        var tick = timer.WaitForNextTickAsync(lifetime.Token).AsTask();
        var commandReady = commands.Reader.WaitToReadAsync(lifetime.Token).AsTask();
        double discover = 0, publish = 0;
        try
        {
            while (!closing)
            {
                for (var count = 0; count < 64 && commands.Reader.TryRead(out var action); count++) action();
                if (binding?.IsCompleted == true) {
                    try { var result = binding.GetAwaiter().GetResult(); if (options.Enabled && !closing && result.Process.Identity.Path.Equals(Path.Combine(clientDirectory, clientSpec.ExecutableName), StringComparison.OrdinalIgnoreCase)) Attach(result.Process, result.Attempt, result.Archive, result.Observer); else { result.Observer?.Dispose(); result.Process.Dispose(); } }
                    catch (Exception) { retryAfter[bindingPid] = clock.Elapsed.TotalMilliseconds + 30000; error = "process_binding_failed"; }
                    binding = null; bindingObserver = null;
                }
                var now = clock.Elapsed.TotalMilliseconds;
                if (options.Enabled)
                {
                    if (now >= discover) { try { Discover(); } catch (Exception) { error = "discovery_failed"; } discover = now + 2000; }
                    foreach (var s in sessions.ToArray()) try { Sample(s, clock.Elapsed.TotalMilliseconds); } catch (Exception) { error = "collector_read_failed"; End(s, "collector_error"); }
                }
                if (now >= publish) { Publish(); publish = now + 1000; }
                await Task.WhenAny(tick, commandReady);
                if (tick.IsCompleted) { if (!await tick) break; tick = timer.WaitForNextTickAsync(lifetime.Token).AsTask(); }
                if (commandReady.IsCompleted) { if (!await commandReady) break; commandReady = commands.Reader.WaitToReadAsync(lifetime.Token).AsTask(); }
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        finally {
            if (binding is not null) _ = binding.ContinueWith(task => { if (task.Status == TaskStatus.RanToCompletion) { task.Result.Observer?.Dispose(); task.Result.Process.Dispose(); } }, TaskScheduler.Default);
            while (commands.Reader.TryRead(out var pending)) pending();
            EndAll("launcher_closed"); saves.Writer.TryComplete();
        }
    }
    private async Task WriteLoop()
    {
        try { clips = storage.List(); } catch (Exception) { error = "diagnostic_list_failed"; }
        var retry = new Dictionary<string, (DiagnosticSave Job, int Failures, long Due)>();
        static bool Covers(DiagnosticSave saved, DiagnosticSave pending) =>
            saved.Archive!.Index.LastSequence > pending.Archive!.Index.LastSequence ||
            saved.Archive.Index.LastSequence == pending.Archive.Index.LastSequence &&
            string.CompareOrdinal(saved.Archive.Index.EndedUtc, pending.Archive.Index.EndedUtc) >= 0;
        async Task Write(DiagnosticSave job)
        {
            if (job.Completion is not null) {
                if (retry.ContainsKey(job.Summary.SessionId) && job.Summary.EndReason == "barrier") job.Completion.TrySetException(new IOException("日志尚未写入，请检查保存位置后重试。"));
                else job.Completion.TrySetResult();
                return;
            }
            var id = job.Summary.SessionId;
            var previous = retry.GetValueOrDefault(id);
            if (previous.Job is not null) {
                // Mailbox finals can overtake ordinary snapshots, even past the retry deadline.
                if (Covers(previous.Job, job)) job = previous.Job;
                retry[id] = (job, previous.Failures, previous.Due);
                if (previous.Due > Environment.TickCount64) return;
            }
            try {
                if (previous.Failures > 0 && job.Archive is { } archive) {
                    var integrity = archive.Index.Summary.Integrity! with { DiskWriteFailures = archive.Index.Summary.Integrity!.DiskWriteFailures + previous.Failures, CompletionStatus = "degraded_disk_error" };
                    var index = archive.Index with { Summary = archive.Index.Summary with { Integrity = integrity } };
                    job = job with { Summary = index.Summary, Archive = archive with { Index = index } };
                }
                save(job);
                if (retry.TryGetValue(id, out var pending) && Covers(job, pending.Job)) retry.Remove(id);
                writeFailed = retry.Count > 0;
                clips = storage.List();
                if (!writeFailed && error is "diagnostic_write_failed" or "writer_queue_full") error = "";
            } catch (Exception e) when (e is IOException or InvalidDataException or JsonException or UnauthorizedAccessException) {
                Interlocked.Increment(ref diskWriteFailures); writeFailed = true; error = "diagnostic_write_failed";
                var failures = previous.Failures + 1;
                if (retry.ContainsKey(id) || retry.Count < 5) retry[id] = (job, failures, Environment.TickCount64 + (failures == 1 ? 1000 : failures == 2 ? 5000 : 30000));
                else Interlocked.Increment(ref criticalCommandDropped);
            }
            await Task.CompletedTask;
        }
        while (true) {
            foreach (var (id, _) in terminalSaves.ToArray()) if (terminalSaves.TryRemove(id, out var terminal)) await Write(terminal);
            while (saves.Reader.TryRead(out var job)) await Write(job);
            foreach (var pending in retry.Values.Where(x => x.Due <= Environment.TickCount64).ToArray()) await Write(pending.Job);
            var registry = Interlocked.Exchange(ref registryToWrite, null);
            if (registry is not null) try { SafeFiles.Atomic(Path.Combine(root, "processes.json"), JsonSerializer.SerializeToUtf8Bytes(registry, DiagnosticJson.Default.ProcessIdentityArray)); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { error = "process_registry_write_failed"; }
            if (saves.Reader.Completion.IsCompleted && terminalSaves.IsEmpty) break;
            await Task.Delay(100);
        }
    }
    private void Publish()
    {
        var rows = sessions.Select(s => new DiagnosticInstance(s.Id, s.Process!.Window, s.Process!.Identity.Pid, s.StartedUtc, s.Phase, s.Process!.Version, true, s.CrashStatus)).ToArray();
        var phase = !options.Enabled ? "off" : error != "" ? "error" : sessions.Count > 0 ? "basic" : "waiting";
        var message = phase switch { "off" => "已关闭", "error" => "日志记录异常：" + error, "basic" => "正在记录本次启动", _ => binding is not null ? "正在读取游戏版本" : "等待游戏启动" };
        status = new(options.Enabled, phase, message, rows, clips);
    }
    private async Task NotifyLoop()
    {
        DiagnosticStatus? last = null;
        while (!closing) {
            var current = status;
            if (!ReferenceEquals(last, current)) {
                last = current;
                try { Changed?.Invoke(); } catch (Exception) { /* A slow/broken UI pipe cannot block sampling. */ }
            }
            await Task.Delay(200);
        }
    }
    public void Dispose()
    {
        closing = true; commands.Writer.TryComplete(); lifetime.Cancel();
        // A synchronous filesystem call cannot be cancelled; it must not delay launcher exit.
        worker.Wait(TimeSpan.FromSeconds(1)); writer.Wait(TimeSpan.FromSeconds(1));
    }
}
