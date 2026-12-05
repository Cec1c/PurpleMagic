using System.Text;
using System.Text.Json;
using Dnf90.Launcher;
using Dnf90.Launcher.Diagnostics;
using ServerS5A3;

internal static class LegacyPreferencesMigrationChecks
{
    internal static void Run(string temporary, PlayerProfile profile, Action<bool, string> check)
    {
        var root = Path.Combine(temporary, "legacy-preferences");
        var appData = Path.Combine(root, "isolated-appdata");
        string Source(string flavor) => Path.Combine(appData, flavor == "anticheat" ? "DNF90Launcher-anticheat" : "DNF90Launcher", "preferences.json");
        LauncherPaths Slot(string label) {
            var slot = Path.Combine(root, label, "portable", new string('a', 64));
            Directory.CreateDirectory(Path.Combine(slot, "app"));
            File.WriteAllText(Path.Combine(slot, ".portable.json"), "{}");
            File.WriteAllText(Path.Combine(slot, "launcher.id"), LauncherPaths.BundleMarker);
            return LauncherPaths.ResolveFromAppDirectory(Path.Combine(slot, "app"), LauncherBuild.Flavor);
        }
        string Target(LauncherPaths paths) => Path.Combine(paths.StateRoot, "preferences.json");
        void Seed(string flavor, string json) {
            Directory.CreateDirectory(Path.GetDirectoryName(Source(flavor))!);
            File.WriteAllText(Source(flavor), json, new UTF8Encoding(false));
        }
        var client = Path.Combine(root, "selected-client"); ClientDirectoryChecks.SeedClientStructure(client);
        foreach (var flavor in new[] { "standard", "anticheat" }) {
            var old = new Preferences(client, "migtest01", true, false, true, new(Enabled: false, ConsentVersion: 3), 1);
            Seed(flavor, JsonSerializer.Serialize(old, WireJson.Default.Preferences));
            var sourceBytes = File.ReadAllBytes(Source(flavor));
            var directory = Path.GetDirectoryName(Source(flavor))!;
            foreach (var name in new[] { "bootstrap.json", "instance.lock", "bundle-downloads.zip" }) File.WriteAllText(Path.Combine(directory, name), "must not migrate");
            var slot = Slot("success-" + flavor); var destination = Target(slot);
            var imported = LegacyPreferencesMigration.Import(slot, destination, flavor, () => appData);
            check(imported == old, "same-channel migration preserves only permitted settings " + flavor);
            check(JsonSerializer.Deserialize(File.ReadAllBytes(destination), WireJson.Default.Preferences) == old, "migration atomically persists preferences " + flavor);
            check(sourceBytes.SequenceEqual(File.ReadAllBytes(Source(flavor))), "legacy preferences remain byte-for-byte unchanged " + flavor);
            check(Directory.GetFiles(slot.StateRoot).Select(Path.GetFileName).SequenceEqual(new[] { "preferences.json" }), "no bootstrap, download or instance lock is imported " + flavor);
            LegacyPreferencesMigration.Import(slot, destination, flavor, () => throw new Exception("existing destination accessed AppData"));
            check(JsonSerializer.Deserialize(File.ReadAllBytes(destination), WireJson.Default.Preferences) == old, "existing destination prevents even resolving legacy root " + flavor);
            var other = flavor == "standard" ? "anticheat" : "standard";
            File.Delete(Source(flavor)); Seed(other, "{\"account\":\"other-channel\",\"rememberAccount\":true}");
            var isolated = Slot("cross-channel-" + flavor);
            check(LegacyPreferencesMigration.Import(isolated, Target(isolated), flavor, () => appData) == new Preferences() && !File.Exists(Target(isolated)), "opposite channel is never a fallback " + flavor);
        }
        var fresh = Slot("fresh") with { IsLegacyAppDataInstall = false };
        check(LegacyPreferencesMigration.Import(fresh, "\0", LauncherBuild.Flavor, () => throw new Exception("new install resolved AppData")) == new Preferences(), "new install does not access destination or resolve AppData for migration");
        using (var engine = new LauncherEngine(profile, fresh.StateRoot, fresh, () => throw new Exception("new engine resolved AppData"))) {
            check(!engine.State.LegacySingleFileEntry, "new install wire flag defaults false");
        }
        foreach (var bad in new[] { "", "{broken", "null", "[]", "{\"rememberAccount\":42}", new string(' ', 65537) }) {
            Seed(LauncherBuild.Flavor, bad); var slot = Slot("invalid-" + Guid.NewGuid().ToString("N"));
            check(LegacyPreferencesMigration.Import(slot, Target(slot), LauncherBuild.Flavor, () => appData) == new Preferences() && !File.Exists(Target(slot)), "invalid or oversized legacy preferences safely ignored");
        }
        Seed(LauncherBuild.Flavor, "{}" + new string(' ', 65534));
        var boundary = Slot("exact-limit");
        check(LegacyPreferencesMigration.Import(boundary, Target(boundary), LauncherBuild.Flavor, () => appData) == new Preferences() && File.Exists(Target(boundary)), "exact 64 KiB valid JSON is accepted");
        foreach (var remember in new[] { true, false }) {
            Seed(LauncherBuild.Flavor, JsonSerializer.Serialize(new Preferences(new('x', 1001), new('a', remember ? 65 : 10), remember), WireJson.Default.Preferences));
            var slot = Slot("limits-" + remember); var prefs = LegacyPreferencesMigration.Import(slot, Target(slot), LauncherBuild.Flavor, () => appData);
            check(prefs.ClientDirectory == "" && prefs.Account == "" && prefs.RememberAccount == remember, "overlong fields and unremembered account are not imported");
        }
        Seed(LauncherBuild.Flavor, JsonSerializer.Serialize(new Preferences(new('x', 1000), new('a', 64)), WireJson.Default.Preferences));
        var exact = Slot("exact-fields"); var exactPrefs = LegacyPreferencesMigration.Import(exact, Target(exact), LauncherBuild.Flavor, () => appData);
        check(exactPrefs.ClientDirectory.Length == 1000 && exactPrefs.Account.Length == 64, "field bounds are inclusive");
        Seed(LauncherBuild.Flavor, "{\"clientDirectory\":null,\"account\":null,\"futureSecret\":\"discard\"}");
        var unknown = Slot("unknown-fields"); var empty = LegacyPreferencesMigration.Import(unknown, Target(unknown), LauncherBuild.Flavor, () => appData);
        check(empty.ClientDirectory == "" && empty.Account == "" && !File.ReadAllText(Target(unknown)).Contains("futureSecret"), "null strings and unknown fields are not persisted");
        var inaccessible = Slot("io-failure");
        check(LegacyPreferencesMigration.Import(inaccessible, Target(inaccessible), LauncherBuild.Flavor, () => throw new IOException("fixture")) == new Preferences(), "legacy I/O failure does not block startup");
        var locked = Slot("locked-source");
        using (var hold = new FileStream(Source(LauncherBuild.Flavor), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            check(LegacyPreferencesMigration.Import(locked, Target(locked), LauncherBuild.Flavor, () => appData) == new Preferences() && !File.Exists(Target(locked)), "locked source safely falls back without modification");
        var collision = Slot("concurrent-target"); var preserved = "{\"account\":\"new-owner\"}";
        LegacyPreferencesMigration.Import(collision, Target(collision), LauncherBuild.Flavor, () => {
            Directory.CreateDirectory(collision.StateRoot); File.WriteAllText(Target(collision), preserved); return appData;
        });
        check(File.ReadAllText(Target(collision)) == preserved && Directory.GetFiles(collision.StateRoot).Length == 1, "create-only atomic migration preserves a concurrently created destination and removes temporary file");
        var racingEngine = Slot("engine-target-race");
        using (var engine = new LauncherEngine(profile, racingEngine.StateRoot, racingEngine, () => {
            Directory.CreateDirectory(racingEngine.StateRoot);
            File.WriteAllText(Target(racingEngine), JsonSerializer.Serialize(new Preferences(client, "new-owner", AutoCheck: false), WireJson.Default.Preferences));
            return appData;
        })) check(engine.State.Preferences.Account == "new-owner", "engine loads a concurrent destination rather than replacing it through client discovery");

        // Both link types must be rejected before opening the old preferences.
        var real = Path.Combine(root, "link-target"); Directory.CreateDirectory(real);
        File.WriteAllText(Path.Combine(real, "preferences.json"), "{\"account\":\"linked\"}");
        var linkedRoot = Path.Combine(root, "linked-appdata"); Directory.CreateDirectory(linkedRoot);
        var linkedDirectory = Path.Combine(linkedRoot, LauncherBuild.Flavor == "anticheat" ? "DNF90Launcher-anticheat" : "DNF90Launcher");
        Directory.CreateSymbolicLink(linkedDirectory, real);
        try {
            var slot = Slot("directory-link");
            check(LegacyPreferencesMigration.Import(slot, Target(slot), LauncherBuild.Flavor, () => linkedRoot) == new Preferences() && !File.Exists(Target(slot)), "legacy directory symbolic link is rejected");
        } finally { Directory.Delete(linkedDirectory); }
        Directory.CreateDirectory(linkedDirectory);
        var linkedFile = Path.Combine(linkedDirectory, "preferences.json"); File.CreateSymbolicLink(linkedFile, Path.Combine(real, "preferences.json"));
        try {
            var slot = Slot("file-link");
            check(LegacyPreferencesMigration.Import(slot, Target(slot), LauncherBuild.Flavor, () => linkedRoot) == new Preferences() && !File.Exists(Target(slot)), "legacy preferences symbolic link is rejected");
        } finally { File.Delete(linkedFile); }
        if (OperatingSystem.IsWindows()) {
            Directory.Delete(linkedDirectory);
            var start = new System.Diagnostics.ProcessStartInfo("cmd.exe") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var argument in new[] { "/d", "/c", "mklink", "/J", linkedDirectory, real }) start.ArgumentList.Add(argument);
            using var process = System.Diagnostics.Process.Start(start)!;
            process.StandardOutput.ReadToEnd(); process.StandardError.ReadToEnd(); process.WaitForExit();
            check(process.ExitCode == 0, "isolated legacy directory junction fixture created");
            try {
                var slot = Slot("directory-junction");
                check(LegacyPreferencesMigration.Import(slot, Target(slot), LauncherBuild.Flavor, () => linkedRoot) == new Preferences() && !File.Exists(Target(slot)), "legacy directory junction is rejected");
            } finally { Directory.Delete(linkedDirectory); }
        }

        var guarded = new Preferences(client, "migtest01", true, false, true, new(Enabled: true, ConsentVersion: 1), 1);
        Seed(LauncherBuild.Flavor, JsonSerializer.Serialize(guarded, WireJson.Default.Preferences));
        var original = File.ReadAllBytes(Source(LauncherBuild.Flavor)); var integrated = Slot("engine");
        using (var engine = new LauncherEngine(profile, integrated.StateRoot, integrated, () => appData)) {
            check(engine.State.Preferences.Account == "migtest01" && engine.State.Preferences.ClientDirectory == client && engine.State.CanLogin, "engine startup migrates remembered account and validates selected client");
            check(engine.State.Preferences.Diagnostics is { Enabled: false } && engine.State.Preferences.AntiCheatConsentVersion == 1, "migration preserves diagnostic consent guard and anti-cheat consent version");
            check(engine.State.LegacySingleFileEntry && !engine.State.Message.Contains("旧版单文件入口"), "legacy metadata does not hijack ready message");
            using var wire = JsonDocument.Parse(JsonSerializer.Serialize(engine.State, WireJson.Default.State));
            check(wire.RootElement.GetProperty("legacySingleFileEntry").GetBoolean(), "wire state exposes structured legacy entry flag");
        }
        using (var engine = new LauncherEngine(profile, integrated.StateRoot, integrated, () => throw new Exception("restart read AppData")))
            check(engine.State.Preferences.Account == "migtest01", "engine restart uses existing migrated configuration only");
        check(File.ReadAllBytes(Source(LauncherBuild.Flavor)).SequenceEqual(original), "engine consent normalization never rewrites old preferences");
    }
}
