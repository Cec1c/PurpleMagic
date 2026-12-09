using System.Security.Cryptography;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Dnf90.Launcher.Doctor;

namespace Dnf90.Launcher.Diagnostics;

internal sealed record DiagnosticLine(byte[] Bytes, double Time, bool Full, string Type)
{ public int Cost => Bytes.Length + 128; }

internal sealed class DiagnosticRing(int capacity = 3 * 1024 * 1024)
{
    private readonly Queue<DiagnosticLine> lines = [];
    public long Overwritten { get; private set; }
    public int Bytes { get; private set; }
    public int Count => lines.Count;
    public void Add(DiagnosticLine line)
    {
        if (line.Cost > capacity) { Overwritten++; return; }
        lines.Enqueue(line); Bytes += line.Cost;
        while (lines.Count > 0 && (Bytes > capacity || line.Time - lines.Peek().Time > 120000)) { Bytes -= lines.Dequeue().Cost; Overwritten++; }
        // Every retained delta chain has a retained full snapshot.
        while (lines.Count > 0 && lines.Peek().Type == "sample" && !lines.Peek().Full) { Bytes -= lines.Dequeue().Cost; Overwritten++; }
    }
    public DiagnosticLine[] Snapshot()
    {
        var result = new List<DiagnosticLine>(); var hasFull = false;
        foreach (var line in lines)
        {
            if (line.Type == "sample") { if (line.Full) hasFull = true; if (!hasFull) continue; }
            result.Add(line);
        }
        return [.. result];
    }
}

internal sealed record DiagnosticSave(DiagnosticSummary Summary, DiagnosticLine[] Lines, string StartedUtc, string EndedUtc)
{ internal TaskCompletionSource? Completion { get; init; } internal bool CriticalTail { get; init; } internal DiagnosticArchive? Archive { get; init; } }

internal sealed record DiagnosticLogIndex(DiagnosticSummary Summary, string StartedUtc, string EndedUtc, long LastSequence, double LastTime, long Bytes, int SchemaVersion = 3);
internal sealed record DiagnosticLogEnvelope(string Type, int SchemaVersion, string CollectorVersion, string ModuleVersion, DiagnosticLogIndex Log);

internal sealed class DiagnosticStorage
{
    public const int MaxLog = 512 * 1024 + 128 * 1024;
    private readonly string root;
    private readonly object gate = new();
    internal DiagnosticStorage(string directory) { root = Path.GetFullPath(directory); }
    private string FileFor(string id)
    {
        if (!Guid.TryParseExact(id, "N", out _)) throw new InvalidDataException("日志编号无效。");
        var path = Path.Combine(root, id + ".zip"); SafeFiles.NoLinks(path); return path;
    }
    private void EnsureRoot() { SafeFiles.NoLinks(root); Directory.CreateDirectory(root); }
    private static byte[] Json<T>(T value, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> type) =>
        DiagnosticPrivacy.Json(JsonSerializer.SerializeToUtf8Bytes(value, type));
    private static byte[] Lines(IEnumerable<DiagnosticRecord> rows)
    {
        using var output = new MemoryStream();
        foreach (var row in rows) { output.Write(Json(row, DiagnosticJson.Default.DiagnosticRecord)); output.WriteByte(10); }
        return output.ToArray();
    }
    internal static DiagnosticRecord[] Events(DiagnosticArchive archive) =>
        archive.Head.Concat(archive.Middle).Concat(archive.Tail).OrderBy(x => x.Sequence).ToArray();
    private static byte[] Gap(DiagnosticIntegrity? integrity)
    {
        if (integrity is null || integrity.Tier1EvictedMiddle + integrity.CriticalEventsLost + integrity.TruncatedRecords + integrity.QueueDropped == 0) return [];
        return Encoding.UTF8.GetBytes($"{{\"type\":\"trace_gap\",\"tier1_evicted_middle\":{integrity.Tier1EvictedMiddle},\"critical_events_lost\":{integrity.CriticalEventsLost},\"truncated_records\":{integrity.TruncatedRecords},\"queue_dropped\":{integrity.QueueDropped}}}\n");
    }
    private static string Beijing(string utc) => DateTimeOffset.TryParse(utc, out var time) ? time.ToOffset(TimeSpan.FromHours(8)).ToString("yyyy-MM-dd HH:mm:ss zzz") : "时间未知";
    private static string Summary(DiagnosticArchive archive)
    {
        var summary = archive.Index.Summary; var integrity = summary.Integrity!;
        var rows = Events(archive);
        var result = new StringBuilder("PurpleMagic 诊断摘要\n");
        result.AppendLine($"开始：{Beijing(archive.Index.StartedUtc)}\n结束／最近记录：{Beijing(archive.Index.EndedUtc)}");
        result.AppendLine($"会话：{integrity.ClientSessionId}\n进程：{integrity.Pid?.ToString() ?? "尚未启动"}\n完整度：{integrity.CompletionStatus}");
        result.AppendLine($"事件序号：{integrity.FirstEventSeq}–{integrity.LastEventSeq}；中段淘汰 {integrity.Tier1EvictedMiddle}，关键丢失 {integrity.CriticalEventsLost}，排队丢弃 {integrity.QueueDropped}，重复折叠 {integrity.DuplicateEventsCollapsed}，写盘失败 {integrity.DiskWriteFailures}");
        result.AppendLine("角色名用于私下支持排查，请仅将此包交给管理员。");
        var name = summary.Context?.Fields.GetValueOrDefault("character_name")?.Value;
        if (name is not null) result.AppendLine("角色：" + name);
        foreach (var row in rows.Where(DiagnosticJournal.IsTerminal).TakeLast(8))
            result.AppendLine($"{Beijing(row.Utc)} · {row.Reason} · 退出码 {row.Fields.GetValueOrDefault("exit_code")?.Value?.ToString() ?? "—"}");
        return DiagnosticPrivacy.Text(result.ToString());
    }
    private static byte[] Package(DiagnosticArchive archive, DoctorReport? doctor = null, string? nativeLog = null)
    {
        var gap = Gap(archive.Index.Summary.Integrity);
        var events = Lines(Events(archive)); var telemetry = Lines(archive.Telemetry);
        if (events.Length + gap.Length > 512 * 1024 || telemetry.Length > 128 * 1024) throw new InvalidDataException("日志预算超限。");
        using var output = new MemoryStream();
        using (var zip = new ZipArchive(output, ZipArchiveMode.Create, true)) {
            void Entry(string name, byte[] bytes) { using var stream = zip.CreateEntry(name, CompressionLevel.Fastest).Open(); stream.Write(bytes); }
            Entry("summary.txt", Encoding.UTF8.GetBytes(string.Concat(((nativeLog ?? "") + (doctor?.Summary + "\n" ?? "") + Summary(archive)).Take(4000))));
            if (doctor is not null) Entry("doctor-report.json", DoctorBundle.Encode(doctor));
            Entry("manifest.json", Json(archive.Index, DiagnosticJson.Default.DiagnosticLogIndex));
            Entry("integrity.json", Json(archive.Index.Summary.Integrity!, DiagnosticJson.Default.DiagnosticIntegrity));
            Entry("events.jsonl", [.. gap, .. events]); Entry("telemetry.jsonl", telemetry);
            var crash = archive.Tail.Where(x => x.Reason == "native_exception").ToArray();
            if (crash.Length > 0) Entry("crash-evidence.json", Json(crash, DiagnosticJson.Default.DiagnosticRecordArray));
        }
        return output.ToArray();
    }
    internal DiagnosticArchive? ReadArchive(string id)
    {
        lock (gate) {
            var path = FileFor(id); if (!File.Exists(path)) return null;
            if (new FileInfo(path).Length > 2 * 1024 * 1024) throw new InvalidDataException("诊断包大小无效。");
            using var file = File.OpenRead(path); using var zip = new ZipArchive(file, ZipArchiveMode.Read);
            if (zip.Entries.Select(x => x.FullName).Distinct().Count() != zip.Entries.Count ||
                zip.Entries.Any(x => x.FullName is not ("summary.txt" or "manifest.json" or "integrity.json" or "events.jsonl" or "telemetry.jsonl" or "crash-evidence.json" or "doctor-report.json")))
                throw new InvalidDataException("诊断包文件清单无效。");
            byte[] Read(string name, int limit) {
                var entry = zip.GetEntry(name) ?? throw new InvalidDataException("诊断包不完整。");
                if (entry.Length > limit) throw new InvalidDataException("诊断包条目超限。");
                using var source = entry.Open(); using var target = new MemoryStream();
                var buffer = new byte[8192]; int count;
                while ((count = source.Read(buffer, 0, Math.Min(buffer.Length, limit + 1 - (int)target.Length))) > 0) {
                    target.Write(buffer, 0, count);
                    if (target.Length > limit) throw new InvalidDataException("诊断包条目超限。");
                }
                return target.ToArray();
            }
            var metadata = Read("manifest.json", 64 * 1024);
            using (var parsed = JsonDocument.Parse(metadata)) DiagnosticContextPolicy.CheckJson(parsed.RootElement);
            var index = JsonSerializer.Deserialize(metadata, DiagnosticJson.Default.DiagnosticLogIndex)!;
            if (index.SchemaVersion != 6 || index.Summary.SessionId != id || index.Summary.Integrity is null) throw new InvalidDataException("诊断包会话或版本无效。");
            var integrityBytes = Read("integrity.json", 8192);
            using (var parsed = JsonDocument.Parse(integrityBytes)) DiagnosticContextPolicy.CheckJson(parsed.RootElement);
            if (JsonSerializer.Deserialize(integrityBytes, DiagnosticJson.Default.DiagnosticIntegrity) != index.Summary.Integrity) throw new InvalidDataException("完整性元数据不一致。");
            if (index.Summary.Context is { } context) index = index with { Summary = index.Summary with { Context = DiagnosticContextPolicy.Project(context) } };
            _ = Read("summary.txt", 16384);
            if (zip.GetEntry("doctor-report.json") is not null) DoctorBundle.Validate(Read("doctor-report.json", 128 * 1024));
            if (zip.GetEntry("crash-evidence.json") is not null) {
                using var parsed = JsonDocument.Parse(Read("crash-evidence.json", 129 * 1024));
                DiagnosticContextPolicy.CheckJson(parsed.RootElement);
            }
            DiagnosticRecord[] Rows(string name, int limit) {
                var bytes = Read(name, limit);
                if (bytes.Length > 0 && bytes[^1] != 10) throw new InvalidDataException("日志行不完整。");
                var rows = new List<DiagnosticRecord>(); long sequence = 0;
                foreach (var line in Encoding.UTF8.GetString(bytes).Split('\n', StringSplitOptions.RemoveEmptyEntries)) {
                    using var parsed = JsonDocument.Parse(line); DiagnosticContextPolicy.CheckJson(parsed.RootElement);
                    if (parsed.RootElement.TryGetProperty("type", out var kind) && kind.GetString() == "trace_gap") continue;
                    var row = JsonSerializer.Deserialize(line, DiagnosticJson.Default.DiagnosticRecord)!;
                    if (row.SessionId != id || row.Sequence <= sequence || row.Sequence > index.LastSequence || row.RecordVersion != 4) throw new InvalidDataException("日志序号或会话无效。");
                    sequence = row.Sequence; rows.Add(DiagnosticPrivacy.Record(row));
                }
                return rows.ToArray();
            }
            var events = Rows("events.jsonl", 512 * 1024); var performance = Rows("telemetry.jsonl", 128 * 1024);
            var integrity = index.Summary.Integrity;
            var all = events.Concat(performance).OrderBy(x => x.Sequence).ToArray();
            if (integrity.ClientSessionId != id || integrity.LaunchInstanceId != id || integrity.LastEventSeq != index.LastSequence ||
                all.Select(x => x.Sequence).Distinct().Count() != all.Length || all.Length != index.Summary.Records ||
                all.Any(x => x.LastSequence is { } last && (last < x.Sequence || last > index.LastSequence)) ||
                performance.Any(x => x.Type != "performance" || x.Fields.Keys.Any(k => k is not ("cpu_pct" or "ws_mb" or "private_mb" or "vm_mb" or "sys_commit_pct" or "hung"))))
                throw new InvalidDataException("日志完整性或采样字段无效。");
            var archive = new DiagnosticArchive(index, events.Where(DiagnosticJournal.IsAnchor).ToArray(),
                events.Where(x => !DiagnosticJournal.IsAnchor(x) && !DiagnosticJournal.IsTerminal(x)).ToArray(), events.Where(DiagnosticJournal.IsTerminal).ToArray(), performance);
            if (archive.Head.Sum(DiagnosticJournal.Cost) > DiagnosticJournal.HeadLimit || archive.Middle.Sum(DiagnosticJournal.Cost) > DiagnosticJournal.MiddleLimit || archive.Tail.Sum(DiagnosticJournal.Cost) > DiagnosticJournal.TailLimit)
                throw new InvalidDataException("日志分区预算无效。");
            return archive;
        }
    }
    internal DiagnosticLogIndex? ReadIndex(string id) => ReadArchive(id)?.Index;
    private DiagnosticLogIndex[] Indexes()
    {
        EnsureRoot(); var indexes = new List<DiagnosticLogIndex>();
        foreach (var file in Directory.EnumerateFiles(root, "*.zip")) {
            var id = Path.GetFileNameWithoutExtension(file); if (!Guid.TryParseExact(id, "N", out _)) continue;
            try { if (ReadIndex(id) is { } index) indexes.Add(index); }
            catch (Exception e) when (e is IOException or InvalidDataException or JsonException or UnauthorizedAccessException) { }
        }
        return indexes.OrderByDescending(x => x.StartedUtc).ThenByDescending(x => x.Summary.SessionId).ToArray();
    }
    internal void Cleanup() { lock (gate) foreach (var old in Indexes().Skip(5)) File.Delete(FileFor(old.Summary.SessionId)); }
    internal DiagnosticClip[] List()
    {
        lock (gate) { Cleanup(); return Indexes().Select(x => new DiagnosticClip(x.Summary.SessionId, x.Summary.SessionId, x.StartedUtc, x.EndedUtc, x.Summary.EndReason, new FileInfo(FileFor(x.Summary.SessionId)).Length, x.Summary.Categories)).ToArray(); }
    }
    internal void Save(DiagnosticSave job)
    {
        lock (gate) {
            EnsureRoot(); var id = job.Summary.SessionId; var previous = ReadArchive(id);
            var existing = previous is null ? Indexes() : [];
            if (previous is null && existing.Length >= 5 && string.CompareOrdinal(job.StartedUtc, existing[4].StartedUtc) < 0) return;
            var archive = job.Archive;
            if (archive is not null && previous is not null && (archive.Index.LastSequence < previous.Index.LastSequence ||
                archive.Index.LastSequence == previous.Index.LastSequence && string.CompareOrdinal(archive.Index.EndedUtc, previous.Index.EndedUtc) < 0)) return;
            if (archive is null) {
                var journal = new DiagnosticJournal(); if (previous is not null) journal.Restore(previous);
                var sequence = previous?.Index.LastSequence ?? 0; var time = previous?.Index.LastTime ?? 0;
                foreach (var line in job.Lines) {
                    var record = JsonSerializer.Deserialize(line.Bytes, DiagnosticJson.Default.DiagnosticRecord)!;
                    if (record.SessionId != id) throw new InvalidDataException("日志会话不匹配。");
                    if (record.Sequence <= sequence) continue;
                    journal.Add(record); sequence = record.Sequence; time = record.MonotonicMs;
                }
                var summary = job.Summary;
                if (summary.Context is { } context) summary = summary with { Context = DiagnosticContextPolicy.Project(context) };
                var integrity = summary.Integrity ?? new(id, id, null, null, sequence == 0 ? 0 : 1, sequence, job.StartedUtc, job.EndedUtc);
                integrity = integrity with { LastEventSeq = sequence, CoverageEndedUtc = job.EndedUtc, Tier1EvictedMiddle = journal.EvictedMiddle, CriticalEventsLost = journal.CriticalLost,
                    DuplicateEventsCollapsed = journal.Collapsed, TruncatedRecords = journal.Truncated, BudgetBytesUsed = journal.EventBytes,
                    CompletionStatus = journal.EvictedMiddle + journal.CriticalLost + journal.Truncated > 0 ? "degraded_overflow" : job.Summary.EndReason == "recording" ? "incomplete_active" : "complete" };
                archive = journal.Snapshot(new(summary with { Integrity = integrity }, job.StartedUtc, job.EndedUtc, sequence, time, journal.EventBytes + journal.PerformanceBytes, 6));
            }
            var retainedBytes = Events(archive).Sum(DiagnosticJournal.Cost) + Gap(archive.Index.Summary.Integrity).Length;
            var index = archive.Index with { Summary = archive.Index.Summary with { Records = archive.Head.Length + archive.Middle.Length + archive.Tail.Length + archive.Telemetry.Length,
                Integrity = archive.Index.Summary.Integrity! with { BudgetBytesUsed = retainedBytes } } };
            archive = archive with { Index = index };
            SafeFiles.Atomic(FileFor(id), Package(archive), job.Summary.EndReason != "recording");
            Cleanup();
        }
    }
    internal DiagnosticExport Export(string id, string target, DoctorReport? doctor = null, string? nativeLog = null)
    {
        lock (gate) {
            var archive = ReadArchive(id) ?? throw new InvalidDataException("这份日志已清理，请选择最近的日志。");
            target = Path.GetFullPath(target); SafeFiles.NoLinks(target);
            if (!Path.GetExtension(target).Equals(".zip", StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("请保存为 .zip 文件。");
            var relative = Path.GetRelativePath(root, target);
            if (!Directory.Exists(Path.GetDirectoryName(target)) || !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) && !Path.IsPathRooted(relative)) throw new InvalidDataException("请选择日志存储区以外的保存位置。");
            var bytes = Package(archive, doctor, nativeLog); SafeFiles.Atomic(target, bytes);
            return new(target, bytes.Length, Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(), 1);
        }
    }
    internal static DiagnosticExport ExportDoctorOnly(DoctorReport report, string target)
    {
        target = Path.GetFullPath(target); SafeFiles.NoLinks(target);
        if (!Path.GetExtension(target).Equals(".zip", StringComparison.OrdinalIgnoreCase) || !Directory.Exists(Path.GetDirectoryName(target))) throw new InvalidDataException("请选择现有目录中的 .zip 文件。");
        var integrity = new DiagnosticIntegrity(report.ScanId, report.ScanId, null, null, 0, 0, report.StartedUtc, report.CompletedUtc ?? report.StartedUtc);
        var summary = new DiagnosticSummary(report.ScanId, report.ScanId, "", "", 0, "launcher", "doctor_only", 0, 0, 0, 0, false, ["game_session_not_collected"], ["doctor"], 1000, Integrity: integrity);
        var index = new DiagnosticLogIndex(summary, report.StartedUtc, report.CompletedUtc ?? report.StartedUtc, 0, 0, 0, 6);
        var bytes = Package(new(index, [], [], [], []), report); SafeFiles.Atomic(target, bytes);
        return new(target, bytes.Length, Trust.Digest(bytes), 0);
    }
}
