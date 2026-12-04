using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Dnf90.Launcher.Doctor;

internal static class DoctorSystemChecks
{
    internal static async Task Run(string root, Action<bool, string> check)
    {
        if (!OperatingSystem.IsWindows()) return;
        var modules = Path.Combine(root, "untrusted-modules");
        var marker = Path.Combine(root, "module-loaded.txt");
        foreach (var (name, command) in new[] { ("NetSecurity", "Get-NetFirewallRule"), ("CimCmdlets", "Get-CimInstance") }) {
            var module = Path.Combine(modules, name); Directory.CreateDirectory(module);
            File.WriteAllText(Path.Combine(module, name + ".psd1"),
                "@{RootModule='" + name + ".psm1';ModuleVersion='1.0';FunctionsToExport=@('" + command + "')}\n");
            File.WriteAllText(Path.Combine(module, name + ".psm1"),
                "[IO.File]::WriteAllText($env:PM_DOCTOR_TEST_MODULE_MARKER,'loaded')\nfunction " + command + " { param($PolicyStore) }\n");
        }
        var priorPath = Environment.GetEnvironmentVariable("PSModulePath");
        var priorMarker = Environment.GetEnvironmentVariable("PM_DOCTOR_TEST_MODULE_MARKER");
        var powershell = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try {
            Environment.SetEnvironmentVariable("PSModulePath", modules + Path.PathSeparator + priorPath);
            Environment.SetEnvironmentVariable("PM_DOCTOR_TEST_MODULE_MARKER", marker);
            // Positive control: the inherited path really resolves the harmless fake module.
            var start = new ProcessStartInfo(Path.Combine(powershell, "powershell.exe")) {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
            };
            foreach (var arg in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-EncodedCommand",
                Convert.ToBase64String(Encoding.Unicode.GetBytes("$ErrorActionPreference='Stop';Get-NetFirewallRule -PolicyStore ActiveStore")) }) start.ArgumentList.Add(arg);
            using (var control = Process.Start(start)!) {
                try {
                    var output = control.StandardOutput.ReadToEndAsync(); var error = control.StandardError.ReadToEndAsync();
                    await Task.WhenAll(output, error, control.WaitForExitAsync(timeout.Token));
                    check(control.ExitCode == 0 && File.Exists(marker), "doctor module fixture proves NoProfile still auto-loads inherited user module");
                } finally { if (!control.HasExited) { control.Kill(entireProcessTree: true); await control.WaitForExitAsync(); } }
            }
            File.Delete(marker);

            // The real production read entry never creates/deletes a firewall rule.
            _ = await DoctorSystem.Firewall(root, timeout.Token);
            check(!File.Exists(marker), "doctor production firewall read never executes inherited fake NetSecurity or CimCmdlets module");
            _ = await DoctorSystem.Security(root, timeout.Token);
            check(!File.Exists(marker), "doctor security probe uses explicit system dependencies with auto-loading disabled");
            var provenance = await DoctorSystem.Run(DoctorSystem.FirewallScript + "\n" + """
$cim=Microsoft.PowerShell.Core\Get-Command CimCmdlets\Get-CimInstance
@{search=$env:PSModulePath;autoload=[string]$PSModuleAutoLoadingPreference;firewall=(Microsoft.PowerShell.Core\Get-Command NetSecurity\Get-NetFirewallRule).Module.Path;cim=$cim.Module.ModuleBase;cimGac=$cim.ImplementingType.Assembly.GlobalAssemblyCache}|Microsoft.PowerShell.Utility\ConvertTo-Json -Compress
""", new(Path.Combine(root, "DNF.exe")), timeout.Token);
            using var facts = JsonDocument.Parse(Encoding.UTF8.GetString(provenance).Trim().Split('\n')[^1]);
            var trustedModules = Path.Combine(powershell, "Modules");
            check(facts.RootElement.GetProperty("search").GetString()!.Equals(trustedModules, StringComparison.OrdinalIgnoreCase) &&
                facts.RootElement.GetProperty("autoload").GetString() == "None", "doctor PowerShell disables module auto-loading and keeps only protected system search path");
            foreach (var field in new[] { "firewall", "cim" })
                check(Path.GetFullPath(facts.RootElement.GetProperty(field).GetString()!).StartsWith(trustedModules + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase),
                    "doctor command comes from fixed system module: " + field);
            check(facts.RootElement.GetProperty("cimGac").GetBoolean(), "doctor CIM system manifest binds protected GAC implementation");

            var rejected = false;
            try { await DoctorSystem.Run(DoctorSystem.FirewallMutation, new(Path.Combine(root, "DNF.exe"), "invalid-read-only-fixture"), timeout.Token); }
            catch (IOException) { rejected = true; }
            check(rejected && !File.Exists(marker), "doctor mutation prefix stays isolated and rejects unknown operation without firewall writes");
        } finally {
            Environment.SetEnvironmentVariable("PSModulePath", priorPath);
            Environment.SetEnvironmentVariable("PM_DOCTOR_TEST_MODULE_MARKER", priorMarker);
        }
    }
}
