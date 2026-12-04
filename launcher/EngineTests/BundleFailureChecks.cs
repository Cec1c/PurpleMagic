using System.ComponentModel;
using System.Text.Json;
using Dnf90.Launcher;

internal static class BundleFailureChecks
{
    internal static void Run(string temp, Action<bool,string> check)
    {
        foreach (var (code, reason) in new[] { (32,"sharing-violation"),(33,"sharing-violation"),(5,"access-denied"),(112,"disk-full"),(39,"disk-full"),(183,"io-error") })
        {
            var error = new IOException("private path must not be persisted", unchecked((int)0x80070000) | code);
            check(BundleInstaller.FailureReason(error)==reason, "distinct Windows update failure " + code);
        }
        check(BundleInstaller.FailureReason(new Win32Exception(5))=="access-denied" && BundleInstaller.NativeError(new Win32Exception(5))==5,"native startup error uses actual Windows code");
        check(BundleInstaller.FailureReason(new InvalidOperationException())=="startup-failed","health failure remains separate from file locks");
        check(BundleInstaller.NativeError(new InvalidOperationException()) == 0, "managed startup failure is not Win32 5385");
        check(BundleInstaller.NativeError(new IOException("managed", unchecked((int)0x80131509))) == 0, "only FACILITY_WIN32 IO errors have native codes");
        check(BundleInstaller.NativeError(new Win32Exception(32)) == 32 && BundleInstaller.NativeError(new IOException("locked", unchecked((int)0x80070020))) == 32, "actual native sharing violation remains 32");
        var safe = StartupFailure.Describe(new RootLocationException("登录器所在目录路径过长 C:\\private\\secret"));
        check(!safe.Contains("private") && StartupFailure.Parse(StartupFailure.Prefix + safe) == safe, "startup exception becomes fixed safe summary");
        check(StartupFailure.Parse(StartupFailure.Prefix + "C:\\private\\secret") == "" && StartupFailure.Parse("stack trace") == "", "unknown stderr is never displayed");
        using (var reader = new StreamReader(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(StartupFailure.Prefix + safe + "\n" + new string('x', 100000)))))
            check(BundleInstaller.CaptureStartupFailure(reader).GetAwaiter().GetResult() == safe, "candidate stderr uses only safe first line and drains remainder");
        using (var reader = new StreamReader(new MemoryStream(System.Text.Encoding.UTF8.GetBytes("[IMPORTANT:flutter] renderer initialized\r\n" + StartupFailure.Prefix + safe + "\nprivate path token=secret"))))
            check(BundleInstaller.CaptureStartupFailure(reader).GetAwaiter().GetResult() == safe, "candidate UI renderer prelude does not hide safe startup failure");
        foreach (var raw in new[] { new string('x', 8192) + "\n" + StartupFailure.Prefix + safe, "private path token=secret\nPM_STARTUP_ERROR:C:\\private\\secret" })
            using (var reader = new StreamReader(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(raw))))
                check(BundleInstaller.CaptureStartupFailure(reader).GetAwaiter().GetResult() == "", "candidate stderr scan is bounded and never exposes arbitrary lines");
        foreach(var reason in new[]{"sharing-violation","access-denied","disk-full","io-error","files-in-use"})
            check(!BundleInstaller.SuppressAutomaticRetry(new("0.2.12",false,reason),"0.2.12"),"fresh launch can retry corrected file failure " + reason);
        check(BundleInstaller.SuppressAutomaticRetry(new("0.2.12",false,"startup-failed"),"0.2.12"),"same unhealthy app does not create an automatic rollback loop");
        check(!BundleInstaller.SuppressAutomaticRetry(new("0.2.12",false,"startup-failed"),"0.2.13"),"new release is not blocked by old health failure");
        var root=Path.Combine(temp,"failure-outcomes");Directory.CreateDirectory(root);
        File.WriteAllText(BundleInstaller.OutcomeFile(root),"{\"version\":\"0.2.10\",\"succeeded\":false,\"reason\":\"files-in-use\"}");
        check(BundleInstaller.PreviousFailure(root)!.Contains("未记录具体原因"),"legacy ambiguous outcome does not assert a current file lock");
        var detailed=new BundleOutcome("0.2.12",false,"access-denied"){Stage="move-old-app",NativeError=5,FailedAtUtc=DateTimeOffset.UtcNow.ToString("O")};
        File.WriteAllBytes(BundleInstaller.OutcomeFile(root),JsonSerializer.SerializeToUtf8Bytes(detailed,WireJson.Default.BundleOutcome));
        check(BundleInstaller.ReadOutcome(root)==detailed,"AOT outcome metadata preserves failure evidence");
        check(BundleInstaller.PreviousFailure(root)!.Contains("访问被拒绝")&&BundleInstaller.PreviousFailure(root)!.Contains("错误 5"),"access denial does not masquerade as another running program");
        var startup = new BundleOutcome("1.2.1", false, "startup-failed") { Stage = "wait-for-health", ExitCode = 2, Detail = safe };
        File.WriteAllBytes(BundleInstaller.OutcomeFile(root), JsonSerializer.SerializeToUtf8Bytes(startup, WireJson.Default.BundleOutcome));
        check(BundleInstaller.ReadOutcome(root) == startup && BundleInstaller.PreviousFailure(root)!.Contains(safe) && !BundleInstaller.PreviousFailure(root)!.Contains("Windows 错误"), "safe startup detail and exit code survive rollback without false Win32 code");
    }
}
