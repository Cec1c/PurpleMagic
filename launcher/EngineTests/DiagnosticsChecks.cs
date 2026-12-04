using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Dnf90.Launcher.Diagnostics;

internal static class DiagnosticsChecks
{
    public static async Task SocketFixtureChild()
    {
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        var serverPort = ((IPEndPoint)server.LocalEndpoint).Port;
        using var client = new TcpClient();
        var acceptTask = server.AcceptTcpClientAsync();
        await client.ConnectAsync(IPAddress.Loopback, serverPort);
        using var accepted = await acceptTask;
        var clientLocalPort = ((IPEndPoint)client.Client.LocalEndPoint!).Port;
        using var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var udpPort = ((IPEndPoint)udp.Client.LocalEndPoint!).Port;
        Console.WriteLine($"{clientLocalPort}:{serverPort}:{udpPort}");
        Console.Out.Flush();
        _ = await Console.In.ReadLineAsync();
    }

    public static async Task Run(Action<bool, string> check)
    {
        // 1. Real live Win32 iphlpapi TCP/UDP child process attribution + PID-reuse rejection
        if (OperatingSystem.IsWindows() && Environment.ProcessPath is { Length: > 0 } selfExe)
        {
            var psi = new ProcessStartInfo(selfExe)
            {
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add("--socket-fixture-child");
            using var child = Process.Start(psi)!;
            try
            {
                var line = await child.StandardOutput.ReadLineAsync() ?? throw new InvalidOperationException("socket child failed");
                var parts = line.Split(':');
                var tcpClientPort = int.Parse(parts[0]);
                var tcpServerPort = int.Parse(parts[1]);
                var udpLocalPort = int.Parse(parts[2]);

                long createdFileTime;
                using (var probe = new ReadOnlyGameProcess(child.Id, selfExe, child.StartTime.ToUniversalTime().ToFileTimeUtc()))
                {
                    createdFileTime = probe.Identity.Created;
                }

                var realTracker = new GameSocketTracker(child.Id, createdFileTime);
                var liveEvents = realTracker.Poll();
                check(liveEvents.Any(e => e.IsOpen && e.Protocol == "tcp" && e.LocalPort == tcpClientPort && e.RemotePort == tcpServerPort && e.TcpState == "ESTABLISHED"),
                    "live Win32 GetExtendedTcpTable attributes child TCP connection");
                check(liveEvents.Any(e => e.IsOpen && e.Protocol == "udp" && e.LocalPort == udpLocalPort && e.BindingState == "bound_local_only"),
                    "live Win32 GetExtendedUdpTable attributes child UDP local bind");

                // PID-reuse safety: wrong ExpectedCreatedFileTimeUtc must reject attribution completely
                var wrongIdentityTracker = new GameSocketTracker(child.Id, createdFileTime + 50_000_000L);
                var mismatchedEvents = wrongIdentityTracker.Poll();
                check(mismatchedEvents.Length == 0, "PID-reuse start-time mismatch suppresses false socket attribution");
            }
            finally
            {
                try { await child.StandardInput.WriteLineAsync("exit"); await child.WaitForExitAsync(); }
                catch { try { child.Kill(); } catch { } }
            }
        }

    }
}
