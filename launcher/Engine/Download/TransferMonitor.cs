using System.Diagnostics;

namespace Dnf90.Launcher;

// A file-wide monitor: four healthy 32 KiB/s streams are one healthy 128 KiB/s transfer.
internal sealed class TransferMonitor : IAsyncDisposable
{
    private readonly CancellationTokenSource stop, stall;
    private readonly Task monitor;
    private readonly TimeSpan idleTimeout;
    private long bytes;
    internal bool Slow { get; private set; }
    internal CancellationToken Token => stall.Token;
    internal TransferMonitor(DownloadTiming timing, TimeSpan idleTimeout, long remaining, Action recovered, CancellationToken cancel)
    {
        this.idleTimeout = idleTimeout;
        stop = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        stall = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        monitor = Run();
        async Task Run()
        {
            var started = Stopwatch.GetTimestamp();
            var window = new DownloadRateWindow(timing);
            var recovery = new DownloadRecoveryWindow();
            try {
                while (true) {
                    await Task.Delay(timing.Interval, stop.Token);
                    var elapsed = Stopwatch.GetElapsedTime(started); var count = Interlocked.Read(ref bytes);
                    if (recovery.Observe(elapsed, count)) recovered();
                    if (window.Observe(elapsed, count, remaining - count)) { Slow = true; stall.Cancel(); return; }
                }
            } catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        }
    }
    internal async ValueTask<int> Read(Stream input, Memory<byte> buffer, CancellationToken cancel)
    {
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(cancel, Token);
        idle.CancelAfter(idleTimeout);
        try {
            var count = await input.ReadAsync(buffer, idle.Token);
            Interlocked.Add(ref bytes, count); return count;
        } catch (OperationCanceledException) when (!cancel.IsCancellationRequested && !Token.IsCancellationRequested) {
            throw new IOException("下载源长时间没有数据。");
        }
    }
    internal async Task StopMonitoring()
    {
        stop.Cancel(); await monitor;
    }
    public async ValueTask DisposeAsync()
    {
        await StopMonitoring(); stop.Dispose(); stall.Dispose();
    }
}
