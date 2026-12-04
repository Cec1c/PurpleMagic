using Dnf90.Launcher;

internal static class LegacySlotChecks
{
    internal static void Run(Action<bool, string> check)
    {
        var scratch = Path.Combine(Path.GetTempPath(), "p" + Guid.NewGuid().ToString("N")[..4]);
        while (Directory.Exists(scratch)) scratch = Path.Combine(Path.GetTempPath(), "p" + Guid.NewGuid().ToString("N")[..4]);
        Directory.CreateDirectory(scratch);
        try {
            foreach (var flavor in new[] { "standard", "anticheat" })
            foreach (var length in new[] { 126, 140 }) {
                var tail = flavor == "standard" ? "portable" : Path.Combine("portable", "anticheat");
                var slotLength = length - scratch.Length - tail.Length - 3 > 64 ? 64 : 16;
                var padding = length - scratch.Length - tail.Length - slotLength - 3;
                var slot = Path.Combine(scratch, new string('x', padding), tail, new string('a', slotLength));
                var app = Path.Combine(slot, "app"); Directory.CreateDirectory(app);
                File.WriteAllText(Path.Combine(slot, ".portable.json"), "{}");
                var identity = Path.Combine(slot, "launcher.id");
                foreach (var suffix in new[] { "", "\n", "\r\n" }) {
                    File.WriteAllText(identity, BundleInstaller.Marker + suffix);
                    var paths = LauncherPaths.ResolveFromAppDirectory(app, flavor);
                    check(paths.IsLegacyAppDataInstall && paths.LauncherRoot.Length == length && paths.Warnings.Contains("替换外层") && paths.Warnings.Contains("路径较长"), "recognized bounded legacy slot " + flavor + length);
                    check(RootLocationGuard.Validate(paths.LauncherRoot, true, 0, allowLegacyLongPath: paths.IsLegacyAppDataInstall) == paths.DataRoot, "legacy length exception keeps normal data ownership " + flavor + length);
                    if (!RootLocationGuard.LongPathsEnabled) Reject(() => RootLocationGuard.Validate(slot, true, 0), check, "new portable entry retains 115 limit");
                }
                foreach (var marker in new[] { "", " " + BundleInstaller.Marker, BundleInstaller.Marker + " ", "\ufeff" + BundleInstaller.Marker, BundleInstaller.Marker + "\n\n", BundleInstaller.Marker + "evil", new string('x', 100000) }) {
                    File.WriteAllText(identity, marker);
                    var paths = LauncherPaths.ResolveFromAppDirectory(app, flavor);
                    check(!paths.IsLegacyAppDataInstall, "invalid identity cannot obtain legacy exemption");
                    if (!RootLocationGuard.LongPathsEnabled) Reject(() => RootLocationGuard.Validate(slot, true, 0, paths.IsLegacyAppDataInstall), check, "forged portable metadata retains path guard");
                }
                File.Delete(identity);
                check(!LauncherPaths.ResolveFromAppDirectory(app, flavor).IsLegacyAppDataInstall, "missing identity is not legacy");
                File.WriteAllText(identity, BundleInstaller.Marker);
                check(!LauncherPaths.ResolveFromAppDirectory(slot, flavor).IsLegacyAppDataInstall, "only app child is legacy");
                check(!LauncherPaths.ResolveFromAppDirectory(app, flavor == "standard" ? "anticheat" : "standard").IsLegacyAppDataInstall, "flavor layout must match");
            }
            var forged = Path.Combine(scratch, "ordinary", new string('a', 64)); Directory.CreateDirectory(Path.Combine(forged, "app"));
            File.WriteAllText(Path.Combine(forged, ".portable.json"), "{}"); File.WriteAllText(Path.Combine(forged, "launcher.id"), BundleInstaller.Marker);
            check(!LauncherPaths.ResolveFromAppDirectory(Path.Combine(forged, "app")).IsLegacyAppDataInstall, "ordinary marker directory is not legacy layout");
            var excessive = Path.Combine(scratch, new string('z', 180 - scratch.Length)); Directory.CreateDirectory(excessive);
            if (!RootLocationGuard.LongPathsEnabled) Reject(() => RootLocationGuard.Validate(excessive, true, 0, true), check, "legacy exception has a 180 character ceiling");
            Reject(() => RootLocationGuard.Validate(@"\\server\share", true, 0, true), check, "legacy exemption does not allow UNC");
            Reject(() => RootLocationGuard.Validate(scratch, false, 0, true), check, "legacy exemption does not allow TEMP");
            Reject(() => RootLocationGuard.Validate(scratch, true, long.MaxValue, true), check, "legacy exemption retains free space check");
        } finally { Directory.Delete(scratch, true); }
    }
    private static void Reject(Action action, Action<bool, string> check, string name)
    {
        try { action(); } catch (RootLocationException) { check(true, name); return; }
        check(false, name);
    }
}
