namespace Dnf90.Launcher.Diagnostics;

internal sealed class DiagnosticTelemetry
{
    private double? previousCpu;
    private double previousTime;
    private double burstUntil;
    internal int IntervalMs { get; private set; } = 10000;
    internal Dictionary<string, DiagnosticField> Sample(Dictionary<string, DiagnosticField> raw, double now)
    {
        DiagnosticField Scale(string key, double divisor) => raw.TryGetValue(key, out var field) && field.Value is { } value
            ? new(value / divisor) : raw.GetValueOrDefault(key) ?? new(null, "read_failed", "metric_unavailable");
        var cpu = raw.GetValueOrDefault("cpu_total_ms")?.Value;
        var cpuPct = cpu is { } current && previousCpu is { } prior && now > previousTime
            ? new DiagnosticField(Math.Clamp((current - prior) / (now - previousTime) * 100 / Environment.ProcessorCount, 0, 100))
            : new DiagnosticField(null, "not_applicable", "awaiting_previous_sample");
        previousCpu = cpu; previousTime = now;
        var responsive = raw.GetValueOrDefault("window_responsive");
        var hung = responsive?.Value is { } r ? new DiagnosticField(r == 0 ? 1 : 0) : responsive ?? new(null, "not_applicable", "window_not_created");
        var vm = Scale("virtual_size_bytes", 1024 * 1024);
        var total = raw.GetValueOrDefault("system_commit_total_bytes")?.Value; var limit = raw.GetValueOrDefault("system_commit_limit_bytes")?.Value;
        if (hung.Value == 1 || vm.Value > 3200) burstUntil = now + 15000;
        IntervalMs = now < burstUntil ? 2000 : 10000;
        return new() { ["cpu_pct"] = cpuPct, ["ws_mb"] = Scale("working_set_bytes", 1024 * 1024),
            ["private_mb"] = Scale("private_bytes", 1024 * 1024), ["vm_mb"] = vm,
            ["sys_commit_pct"] = total is { } t && limit is > 0 ? new(t / limit.Value * 100) : new(null, "read_failed", "system_commit_unavailable"), ["hung"] = hung };
    }
}
