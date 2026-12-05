using Dnf90.Launcher;

internal static class LegacySlotChecks
{
    internal static void Run(Action<bool, string> check)
    {
        var scratch = Path.Combine(Path.GetTempPath(), "p" + Guid.NewGuid().ToString("N")[..4]);
        while (Directory.Exists(scratch)) scratch = Path.Combine(Path.GetTempPath(), "p" + Guid.NewGuid().ToString("N")[..4]);
        Directory.CreateDirectory(scratch);
        try {
            // Cover all three real historical portable layouts:
            // 1. standard in portable/<slot>/app
            // 2. anticheat in portable/anticheat/<slot>/app
            // 3. anticheat migrated in-place inside legacy portable/<slot>/app (e.g. 0.2.x/1.0.x -> 1.1.0 -> 1.2.2)
            var layouts = new[] {
                ("standard", "portable"),
                ("anticheat", Path.Combine("portable", "anticheat")),
                ("anticheat", "portable"),
            };
            foreach (var (flavor, tail) in layouts)
            foreach (var length in new[] { 116, 124, 140 }) {
                var slotLength = length - scratch.Length - tail.Length - 3 > 64 ? 64 : 16;
                var padding = length - scratch.Length - tail.Length - slotLength - 3;
                var slot = Path.Combine(scratch, new string('x', padding), tail, new string('a', slotLength));
                var app = Path.Combine(slot, "app"); Directory.CreateDirectory(app);
                File.WriteAllText(Path.Combine(slot, ".portable.json"), "{}");
                var identity = Path.Combine(slot, "launcher.id");
                foreach (var suffix in new[] { "", "\n", "\r\n" }) {
                    File.WriteAllText(identity, BundleInstaller.Marker + suffix);
                    var paths = LauncherPaths.ResolveFromAppDirectory(app, flavor);
                    check(paths.IsLegacyAppDataInstall && paths.LauncherRoot.Length == length && paths.Warnings.Contains("非必须") && paths.Warnings.Contains("可直接正常游玩") && paths.Warnings.Contains("路径较长"), $"recognized bounded legacy slot {flavor} ({tail}) len={length}");
                    // Explicitly exercise longPathsEnabled=false so dev machines with LongPathsEnabled=1 still enforce the 115/180 boundary.
                    check(RootLocationGuard.ValidateCore(paths.LauncherRoot, true, 0, allowLegacyLongPath: paths.IsLegacyAppDataInstall, longPathsEnabled: false) == paths.DataRoot, $"legacy length exception keeps normal data ownership {flavor} ({tail}) len={length}");
                    Reject(() => RootLocationGuard.ValidateCore(slot, true, 0, allowLegacyLongPath: false, longPathsEnabled: false), check, $"new portable entry retains 115 limit {flavor} ({tail}) len={length}");
                }
                foreach (var marker in new[] { "", " " + BundleInstaller.Marker, BundleInstaller.Marker + " ", "\ufeff" + BundleInstaller.Marker, BundleInstaller.Marker + "\n\n", BundleInstaller.Marker + "evil", new string('x', 100000) }) {
                    File.WriteAllText(identity, marker);
                    var paths = LauncherPaths.ResolveFromAppDirectory(app, flavor);
                    check(!paths.IsLegacyAppDataInstall, "invalid identity cannot obtain legacy exemption");
                    Reject(() => RootLocationGuard.ValidateCore(slot, true, 0, allowLegacyLongPath: paths.IsLegacyAppDataInstall, longPathsEnabled: false), check, "forged portable metadata retains path guard");
                }
                File.Delete(identity);
                check(!LauncherPaths.ResolveFromAppDirectory(app, flavor).IsLegacyAppDataInstall, "missing identity is not legacy");
                File.WriteAllText(identity, BundleInstaller.Marker);
                check(!LauncherPaths.ResolveFromAppDirectory(slot, flavor).IsLegacyAppDataInstall, "only app child is legacy");
                if (tail != "portable") {
                    check(!LauncherPaths.ResolveFromAppDirectory(app, "standard").IsLegacyAppDataInstall, "standard build cannot adopt anticheat legacy slot");
                }
            }
            var forged = Path.Combine(scratch, "ordinary", new string('a', 64)); Directory.CreateDirectory(Path.Combine(forged, "app"));
            File.WriteAllText(Path.Combine(forged, ".portable.json"), "{}"); File.WriteAllText(Path.Combine(forged, "launcher.id"), BundleInstaller.Marker);
            check(!LauncherPaths.ResolveFromAppDirectory(Path.Combine(forged, "app")).IsLegacyAppDataInstall, "ordinary marker directory is not legacy layout");
            var atCeiling = Path.Combine(scratch, new string('y', 179 - scratch.Length)); Directory.CreateDirectory(atCeiling);
            check(atCeiling.Length == 180 && RootLocationGuard.ValidateCore(atCeiling, true, 0, allowLegacyLongPath: true, longPathsEnabled: false) == Path.Combine(atCeiling, LauncherPaths.DataDirectoryName), "legacy exception permits exact 180 character ceiling");
            var excessive = Path.Combine(scratch, new string('z', 180 - scratch.Length)); Directory.CreateDirectory(excessive);
            check(excessive.Length == 181, "excessive length is 181");
            Reject(() => RootLocationGuard.ValidateCore(excessive, true, 0, allowLegacyLongPath: true, longPathsEnabled: false), check, "legacy exception rejects 181 characters");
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
