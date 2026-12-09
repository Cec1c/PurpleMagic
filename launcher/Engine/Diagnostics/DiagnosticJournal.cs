using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Dnf90.Launcher.Diagnostics;

internal sealed record DiagnosticArchive(DiagnosticLogIndex Index, DiagnosticRecord[] Head,
    DiagnosticRecord[] Middle, DiagnosticRecord[] Tail, DiagnosticRecord[] Telemetry);

internal static class DiagnosticPrivacy
{
    internal static string Text(string text)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrEmpty(home)) {
            text = text.Replace(home, "%USERPROFILE%", StringComparison.OrdinalIgnoreCase)
                .Replace(home.Replace('\\', '/'), "%USERPROFILE%", StringComparison.OrdinalIgnoreCase);
        }
        text = Regex.Replace(text, @"99\?[^\s]+", "[redacted-launch]");
        return Regex.Replace(text, @"(?i)\bbearer\s+[^\s,;]+|\b(?:token|password|passwd|secret|ticket|api_key|md5|digest)\s*[:=]\s*[^\s,;]+", "[redacted]");
    }
    internal static byte[] Json(byte[] bytes)
    {
        var root = JsonNode.Parse(bytes)!;
        void Visit(JsonNode? node) {
            if (node is JsonObject obj) foreach (var (key, value) in obj.ToArray()) {
                if (value is JsonValue v && v.TryGetValue<string>(out var text)) obj[key] = Text(text);
                else Visit(value);
            }
            else if (node is JsonArray array) for (var i = 0; i < array.Count; i++) {
                if (array[i] is JsonValue v && v.TryGetValue<string>(out var text)) array[i] = Text(text);
                else Visit(array[i]);
            }
        }
        Visit(root);
        var result = System.Text.Encoding.UTF8.GetBytes(root.ToJsonString());
        using var checkedJson = JsonDocument.Parse(result);
        DiagnosticContextPolicy.CheckJson(checkedJson.RootElement);
        return result;
    }
    internal static DiagnosticRecord Record(DiagnosticRecord record)
    {
        if (record.Context is { } context) record = record with { Context = DiagnosticContextPolicy.Project(context) };
        return JsonSerializer.Deserialize(Json(JsonSerializer.SerializeToUtf8Bytes(record, DiagnosticJson.Default.DiagnosticRecord)), DiagnosticJson.Default.DiagnosticRecord)!;
    }
}

// Only this bounded in-memory state belongs to the monitoring thread. Disk work
// consumes immutable snapshots and cannot take this thread's locks.
internal sealed class DiagnosticJournal
{
    internal const int HeadLimit = 64 * 1024, MiddleLimit = 320 * 1024, TailLimit = 128 * 1024, TelemetryLimit = 128 * 1024;
    private readonly List<(DiagnosticRecord Record, int Bytes)> head = [], middle = [], tail = [], telemetry = [];
    private int headBytes, middleBytes, tailBytes, telemetryBytes;
    internal long EvictedMiddle, CriticalLost, Collapsed, Truncated, EvictedTelemetry;
    internal int EventBytes => headBytes + middleBytes + tailBytes;
    internal int PerformanceBytes => telemetryBytes;
    internal DiagnosticRecord[] Rows() => head.Concat(middle).Concat(tail).Select(x => x.Record).OrderBy(x => x.Sequence).ToArray();
    internal static int Cost(DiagnosticRecord row) => JsonSerializer.SerializeToUtf8Bytes(row, DiagnosticJson.Default.DiagnosticRecord).Length + 1;
    private static string FoldKey(DiagnosticRecord row) => JsonSerializer.Serialize(row with {
        Sequence = 0, Utc = "", MonotonicMs = 0, ReadMs = 0,
        CollapsedCount = 0, FirstUtc = null, LastUtc = null, LastSequence = null,
        Context = row.Context is { } context ? context with { ObservedAt = null, ReceivedAt = null,
            Clock = new("fold_key", null, null, 0, "ignored") } : null,
        Socket = row.Socket is { } socket ? socket with { StreamId = "", PreviousStreamId = null, DurationMs = null } : null
    }, DiagnosticJson.Default.DiagnosticRecord);
    internal static bool IsTerminal(DiagnosticRecord row) => row.Type == "exception" || row.Reason is
        "business_disconnect" or "game_exit" or "process_exited" or "process_early_exit" or "native_exception" or "final_server_context" or "doctor_scan_final";
    internal static bool IsAnchor(DiagnosticRecord row) => !IsTerminal(row) && (row.Type == "identity" || row.Reason is
        "session_start" or "process_started" or "game_bound" or "image_properties" or "metadata_verified" or "client_verified" or "channel_verified" or "doctor_scan");
    internal void Restore(DiagnosticArchive archive)
    {
        foreach (var row in archive.Head) { var n = Cost(row); head.Add((row, n)); headBytes += n; }
        foreach (var row in archive.Middle) { var n = Cost(row); middle.Add((row, n)); middleBytes += n; }
        foreach (var row in archive.Tail) { var n = Cost(row); tail.Add((row, n)); tailBytes += n; }
        foreach (var row in archive.Telemetry) { var n = Cost(row); telemetry.Add((row, n)); telemetryBytes += n; }
        var integrity = archive.Index.Summary.Integrity;
        EvictedMiddle = integrity?.Tier1EvictedMiddle ?? 0; CriticalLost = integrity?.CriticalEventsLost ?? 0;
        Collapsed = integrity?.DuplicateEventsCollapsed ?? 0; Truncated = integrity?.TruncatedRecords ?? 0;
    }
    internal DiagnosticRecord Add(DiagnosticRecord source)
    {
        var row = DiagnosticPrivacy.Record(source);
        var bytes = Cost(row);
        if (row.Type == "performance") {
            if (bytes > TelemetryLimit) { EvictedTelemetry++; return row; }
            telemetry.Add((row, bytes)); telemetryBytes += bytes;
            while (telemetryBytes > TelemetryLimit) { telemetryBytes -= telemetry[0].Bytes; telemetry.RemoveAt(0); EvictedTelemetry++; }
            return row;
        }
        var isTail = IsTerminal(row); var isHead = IsAnchor(row);
        var list = isTail ? tail : isHead ? head : middle;
        var limit = isTail ? TailLimit : isHead ? HeadLimit : MiddleLimit - 512; // Explicit gap record belongs to the middle budget.
        ref var used = ref (isTail ? ref tailBytes : ref (isHead ? ref headBytes : ref middleBytes));
        if (!isHead && !isTail && list.Count > 0) {
            var previous = list[^1]; var prior = previous.Record;
            var foldable = row.Reason == "server_context_unavailable" || row.Socket is not null || row.Quality != "ok";
            if (foldable && row.MonotonicMs >= prior.MonotonicMs && row.MonotonicMs - prior.MonotonicMs <= 5000 &&
                row.Reason == prior.Reason && row.Module == prior.Module && row.Type == prior.Type &&
                FoldKey(row) == FoldKey(prior)) {
                row = prior with { CollapsedCount = prior.CollapsedCount + 1, FirstUtc = prior.FirstUtc ?? prior.Utc, LastUtc = row.Utc, LastSequence = row.Sequence };
                bytes = Cost(row); used -= previous.Bytes; list.RemoveAt(list.Count - 1); Collapsed++;
            }
        }
        if (bytes > limit || isHead && used + bytes > limit) {
            Truncated++; if (isTail || isHead) CriticalLost++; return row;
        }
        list.Add((row, bytes)); used += bytes;
        while (used > limit) {
            used -= list[0].Bytes; list.RemoveAt(0);
            if (isTail) CriticalLost++; else EvictedMiddle++;
        }
        return row;
    }
    internal DiagnosticArchive Snapshot(DiagnosticLogIndex index) => new(index, head.Select(x => x.Record).ToArray(),
        middle.Select(x => x.Record).ToArray(), tail.Select(x => x.Record).ToArray(), telemetry.Select(x => x.Record).ToArray());
}
