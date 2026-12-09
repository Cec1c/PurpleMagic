using ServerS5A3;

namespace Dnf90.Launcher;

public static class GameConfiguration
{
    public static ConfigurationReset Reset(bool confirmed, ClientProfileSpec? spec = null)
    {
        if (!confirmed) throw new InvalidOperationException("请先确认重置本机游戏配置。");
        return ResetFile(NativeChannelHistory.ConfigurationPath(spec), confirmed, () => LauncherEngine.RequireNoGames(spec), spec);
    }

    // Only isolated tests supply a path. The pipe API always resolves the current
    // Windows user's LocalLow folder; client input cannot select a reset target.
    internal static ConfigurationReset ResetFile(string path, bool confirmed, Action requireNoGames, ClientProfileSpec? spec = null)
    {
        if (!confirmed) throw new InvalidOperationException("请先确认重置本机游戏配置。");
        requireNoGames();
        path = Path.GetFullPath(path);
        if (spec?.IsS5A9 == true && (Path.GetFileName(path) != "DNF.cfg" || Path.GetFileName(Path.GetDirectoryName(path)) != "DNF95"))
            throw new InvalidDataException("DNF95 配置路径必须位于 LocalLow/DNF95 目录。");
        SafeFiles.NoLinks(path);
        FileAttributes attributes;
        try { attributes = File.GetAttributes(path); }
        catch (FileNotFoundException) { return new(false, null); }
        catch (DirectoryNotFoundException) { return new(false, null); }
        if ((attributes & FileAttributes.Directory) != 0) throw new IOException("游戏配置路径不是文件。");
        var backup = path + (spec?.IsS5A9 == true ? ".DNF95-reset-" : ".DNF90-reset-") + DateTime.UtcNow.ToString("yyyyMMddHHmmss") + "-" + Guid.NewGuid().ToString("N") + ".bak";
        SafeFiles.NoLinks(backup);
        // Hold a handle that denies writers while allowing the same-volume rename.
        // No decoding, size cap, truncation or delete: even a large/unknown-format
        // file is preserved intact, and an existing backup can never be replaced.
        using var original = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        requireNoGames();
        SafeFiles.NoLinks(path);
        File.Move(path, backup, overwrite: false);
        return new(true, backup);
    }
}
