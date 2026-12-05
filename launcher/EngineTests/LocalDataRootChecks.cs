using Dnf90.Launcher;
using ServerS5A3;

internal static class LocalDataRootChecks
{
    internal static void Run(string temp, Action<bool, string> check)
    {
        var root = Path.Combine(temp, "local-data");
        foreach (var flavor in new[] { "standard", "anticheat" }) {
            var slot = Path.Combine(root, ".purplemagic", "rt", flavor, "0123456789abcdef");
            Directory.CreateDirectory(Path.Combine(slot, "app"));
            File.WriteAllText(Path.Combine(slot, ".portable.json"), "{}");
            var paths = LauncherPaths.ResolveFromAppDirectory(Path.Combine(slot, "app"), flavor);
            check(paths.LauncherRoot == root && paths.InstallRoot == slot && !paths.IsLegacyAppDataInstall, "portable derives outer root " + flavor);
            check(paths.StateRoot == Path.Combine(root, ".purplemagic", "state", flavor) && paths.PortableCacheRoot == Path.GetDirectoryName(slot), "portable shares state across slots " + flavor);
        }
        var bundle = Path.Combine(root, "complete"); Directory.CreateDirectory(bundle);
        File.WriteAllText(Path.Combine(bundle, "launcher.id"), BundleInstaller.Marker);
        var complete = LauncherPaths.ResolveFromAppDirectory(Path.Combine(bundle, "app"));
        check(complete.LauncherRoot == bundle && complete.PortableCacheRoot is null && !complete.IsLegacyAppDataInstall, "complete bundle has no portable cache");
        var old = Path.Combine(root, "DNF90Launcher", "portable", new string('a', 64)); Directory.CreateDirectory(old);
        File.WriteAllText(Path.Combine(old, ".portable.json"), "{}");
        File.WriteAllText(Path.Combine(old, "launcher.id"), BundleInstaller.Marker + "\r\n");
        var legacy = LauncherPaths.ResolveFromAppDirectory(Path.Combine(old, "app"));
        check(legacy.IsLegacyAppDataInstall && legacy.DataRoot == Path.Combine(old, ".purplemagic") && legacy.Warnings.Contains("可直接正常游玩") && legacy.Warnings.Contains("非必须"), "legacy transition stays isolated and explains optional outer shell replacement");
        LegacySlotChecks.Run(check);
        var dev = LauncherPaths.ResolveFromAppDirectory(Path.Combine(root, "development"));
        check(dev.DataRoot == Path.Combine(root, "development", ".purplemagic") && dev.PortableCacheRoot is null, "development state is local");
        foreach (var path in new[] { ".purplemagic/evil.txt", "nested/.PURPLEMAGIC/evil.txt" }) {
            var refused = false; try { SafeFiles.ValidateRelative(path); } catch (InvalidDataException) { refused = true; }
            check(refused, "resource update rejects local data path " + path);
        }
        ClientDirectoryChecks.SeedClientStructure(root);
        var app = Path.Combine(root, ".purplemagic", "rt", LauncherBuild.Flavor, "0123456789abcdef", "app");
        check(ClientDirectoryDiscovery.Find("", "", app, null, temp) == root, "default discovery finds outer portable client without parent environment");
        var wrapper = Path.Combine(temp, "scan-quota"); Directory.CreateDirectory(wrapper);
        ClientDirectoryChecks.SeedClientStructure(Path.Combine(wrapper, ".purplemagic"));
        ClientDirectoryChecks.SeedClientStructure(Path.Combine(wrapper, ".dnf90-update"));
        var client = Path.Combine(wrapper, "game"); ClientDirectoryChecks.SeedClientStructure(client);
        var found = ClientDirectoryDiscovery.Resolve(wrapper, 1);
        check(found.IsValid && found.Path == client && found.ScannedSubdirectories == 1, "internal directories excluded before scan quota and client matching");
    }
}
