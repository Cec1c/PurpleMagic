namespace Dnf90.Launcher.Diagnostics;

// Per-launch completeness survives removal of the manual incident ledger.
internal sealed record DiagnosticIntegrity(
    string ClientSessionId, string LaunchInstanceId, int? Pid, string? ProcessCreatedUtc,
    long FirstEventSeq, long LastEventSeq, string CoverageStartedUtc, string CoverageEndedUtc,
    string CompletionStatus = "incomplete_active", long QueueDropped = 0, long Tier1EvictedMiddle = 0,
    long CriticalEventsLost = 0, long DuplicateEventsCollapsed = 0, long TruncatedRecords = 0,
    long DiskWriteFailures = 0, long BudgetBytesUsed = 0, long BudgetBytesLimit = 512 * 1024);
