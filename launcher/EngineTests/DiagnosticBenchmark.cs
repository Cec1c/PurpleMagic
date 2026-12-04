using System.Diagnostics;
using System.Text.Json;
using Dnf90.Launcher.Diagnostics;

internal static class DiagnosticBenchmark
{
    internal static async Task Run(string output)
    {
        Directory.CreateDirectory(output);
        using var process = Process.GetCurrentProcess();
        using var reader = new ReadOnlyGameProcess(process.Id, Environment.ProcessPath!);
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
        var elapsed = Stopwatch.StartNew();
        var cpu = process.TotalProcessorTime;
        var samples = new List<Dictionary<string, DiagnosticField>>();
        for (var i = 0; i < 5; i++) {
            await timer.WaitForNextTickAsync();
            samples.Add(reader.Performance());
        }
        var result = new { samples = samples.Count, elapsed_seconds = elapsed.Elapsed.TotalSeconds,
            collector_cpu_seconds = (process.TotalProcessorTime - cpu).TotalSeconds,
            resident_process_rights = ReadOnlyGameProcess.Access,
            scope = "isolated collector process; native game performance acceptance is separate" };
        File.WriteAllText(Path.Combine(output, "performance.json"), JsonSerializer.Serialize(result));
    }
}
