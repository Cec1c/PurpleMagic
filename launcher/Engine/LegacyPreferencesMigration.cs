using System.Text.Json;

namespace Dnf90.Launcher;

internal static class LegacyPreferencesMigration
{
    internal static Preferences Import(LauncherPaths paths, string destination, string flavor, Func<string>? legacyAppDataRoot = null)
    {
        // Check both gates before even resolving LocalApplicationData. New
        // installs and previously initialized slots never inspect global state.
        if (!paths.IsLegacyAppDataInstall || File.Exists(destination)) return new();
        try {
            var directoryName = flavor switch {
                "anticheat" => "DNF90Launcher-anticheat",
                "standard" => "DNF90Launcher",
                _ => null
            };
            if (directoryName is null) return new();
            var appData = legacyAppDataRoot?.Invoke() ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrWhiteSpace(appData)) return new();
            var directory = Path.Combine(appData, directoryName);
            var source = Path.Combine(directory, "preferences.json");
            SafeFiles.NoLinks(directory); SafeFiles.NoLinks(source);
            using var stream = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length is <= 0 or > 65536) return new();
            var old = JsonSerializer.Deserialize(stream, WireJson.Default.Preferences);
            if (old is null) return new();
            // Construct the allowlist explicitly; future preference properties
            // must not silently become eligible for migration.
            var imported = new Preferences(
                ClientDirectory: old.ClientDirectory is { Length: <= 1000 } ? old.ClientDirectory : "",
                Account: old.RememberAccount && old.Account is { Length: <= 64 } ? old.Account : "",
                RememberAccount: old.RememberAccount,
                AutoCheck: old.AutoCheck,
                ReducedEffects: old.ReducedEffects,
                Diagnostics: old.Diagnostics,
                AntiCheatConsentVersion: old.AntiCheatConsentVersion);
            // Create-only atomic publication also preserves a configuration
            // that appeared after the initial existence check.
            SafeFiles.Atomic(destination, JsonSerializer.SerializeToUtf8Bytes(imported, WireJson.Default.Preferences), overwrite: false);
            return imported;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or
            System.Security.SecurityException or ArgumentException or NotSupportedException) {
            return new();
        }
    }
}
