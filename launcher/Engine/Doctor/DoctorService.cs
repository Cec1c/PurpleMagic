using System.Collections.Concurrent;

namespace Dnf90.Launcher.Doctor;

// One in-flight unit per key: a slow OS/filesystem provider cannot accumulate
// abandoned threads when the UI retries. Timed-out work remains owned until done.
internal sealed class DoctorSingleFlight
{
    private readonly ConcurrentDictionary<string, Task<DoctorCard>> active = new();
    internal async Task<DoctorCard> Run(DoctorCheck check, CancellationToken token)
    {
        if (active.TryGetValue(check.Id, out var pending) && !pending.IsCompleted)
            return DoctorText.Skip(check.Id, check.Title, "上一次系统检查仍未结束，已复用其占用并跳过本次重复请求。");
        var task = active.GetOrAdd(check.Id, _ => Task.Run(async () => {
            using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(1800));
            try { return await check.Run(timeout.Token); }
            catch (Exception) { return DoctorText.Skip(check.Id, check.Title); }
        }));
        _ = task.ContinueWith(_ => active.TryRemove(new KeyValuePair<string,Task<DoctorCard>>(check.Id, task)), TaskScheduler.Default);
        try { return await task.WaitAsync(TimeSpan.FromMilliseconds(1950), token); }
        catch (Exception) { return DoctorText.Skip(check.Id, check.Title); }
        finally { if (task.IsCompleted) active.TryRemove(new KeyValuePair<string,Task<DoctorCard>>(check.Id, task)); }
    }
}
public sealed class DoctorService
{
    private readonly object gate = new();
    private readonly DoctorSingleFlight flight = new();
    private Task<DoctorReport>? running;
    public DoctorReport? Latest { get; private set; }
    public event Action? Changed;
    internal Task<DoctorReport> Run(DoctorContext context, CancellationToken token = default) => Run(BuildChecks(context), token);
    internal Task<DoctorReport> Run(DoctorCheck[] checks, CancellationToken token = default)
    {
        lock (gate) {
            if (running is { IsCompleted: false }) return running;
            var report = new DoctorReport(Guid.NewGuid().ToString("N"), DateTimeOffset.UtcNow.ToString("O"), null, true, [], Latest?.Repairs ?? []);
            Latest = report;
            running = Task.Run(async () => {
                await Task.WhenAll(checks.Select(async check => {
                    var card = await flight.Run(check, token);
                    lock (gate) Latest = Latest! with { Cards = Latest.Cards.Append(card).OrderBy(c => DoctorText.Rank(c.Status)).ThenBy(c => c.Id, StringComparer.Ordinal).ToArray() };
                    Changed?.Invoke();
                }));
                lock (gate) Latest = Latest! with { Running = false, CompletedUtc = DateTimeOffset.UtcNow.ToString("O") };
                Changed?.Invoke(); return Latest;
            });
            return running;
        }
    }
    internal void AddReceipt(DoctorFixReceipt receipt)
    {
        lock (gate) if (Latest is not null) Latest = Latest with { Repairs = Latest.Repairs.Append(receipt).TakeLast(12).ToArray() };
        Changed?.Invoke();
    }
    private static DoctorCheck[] BuildChecks(DoctorContext c) => [
        ..Checks.PathAndFilesCheck.Create(c), ..Checks.SecurityAndDefenderCheck.Create(c), ..Checks.FirewallCheck.Create(c),
        ..Checks.RuntimeAndProcessCheck.Create(c), ..Checks.NetworkAndUdpCheck.Create(c), ..Checks.RecentFailureCheck.Create(c)];
}
