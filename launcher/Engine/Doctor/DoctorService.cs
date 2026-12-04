namespace Dnf90.Launcher.Doctor;

// One in-flight unit per key: a slow OS/filesystem provider cannot accumulate
// abandoned threads when the UI retries. Timed-out work remains owned until done.
internal sealed class DoctorSingleFlight
{
    private readonly Dictionary<string, Task<DoctorCard>> active = new();
    private readonly object gate = new();
    internal async Task<DoctorCard> Run(DoctorCheck check, CancellationToken token)
    {
        Task<DoctorCard> task;
        lock (gate) {
            if (active.TryGetValue(check.Id, out var pending) && !pending.IsCompleted)
                return DoctorText.Skip(check.Id, check.Title, "上一次系统检查仍未结束，已跳过重复请求。");
            task = active[check.Id] = Task.Run(async () => {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(check.Id is "03_security" or "04_firewall" ? 1450 : 1800);
            try { return await check.Run(timeout.Token); }
            catch (Exception) { return DoctorText.Skip(check.Id, check.Title); }
            });
        }
        void Remove() { lock (gate) if (active.GetValueOrDefault(check.Id) == task) active.Remove(check.Id); }
        _ = task.ContinueWith(_ => Remove(), TaskScheduler.Default);
        try { return await task.WaitAsync(TimeSpan.FromMilliseconds(check.Id is "03_security" or "04_firewall" ? 1500 : 1950), token); }
        catch (Exception) { return DoctorText.Skip(check.Id, check.Title); }
        finally { if (task.IsCompleted) Remove(); }
    }
}
public sealed class DoctorService
{
    private readonly object gate = new();
    private readonly DoctorSingleFlight flight = new();
    private Task<DoctorReport>? running;
    public DoctorReport? Latest { get; private set; }
    public event Action? Changed;
    internal Task<DoctorReport> Run(DoctorContext context, CancellationToken token = default) => Run(BuildChecks(context), token, context.FocusedCheck);
    internal Task<DoctorReport> Run(DoctorCheck[] checks, CancellationToken token = default, string? focusedCheck = null)
    {
        lock (gate) {
            if (running is { IsCompleted: false }) return running;
            var report = new DoctorReport(Guid.NewGuid().ToString("N"), DateTimeOffset.UtcNow.ToString("O"), null, true, [], Latest?.Repairs ?? []);
            Latest = report;
            running = Task.Run(async () => {
                await Task.WhenAll(checks.Select(async check => {
                    var card = await flight.Run(check, token);
                    lock (gate) Latest = Latest! with { Cards = Latest.Cards.Append(card).OrderBy(c => DoctorText.Rank(c.Status)).ThenBy(c => c.Id == focusedCheck ? 0 : 1).ThenBy(c => c.Id, StringComparer.Ordinal).ToArray() };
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
