using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Dnf90.Portable;
using Dnf90.Launcher;

static string Hash(byte[] raw) => Convert.ToHexString(SHA256.HashData(raw)).ToLowerInvariant();
static void Assert(bool condition, string text) { if (!condition) throw new Exception(text); }
static void Reject(Action action)
{
    try { action(); } catch (Exception e) when (e is IOException or InvalidDataException or InvalidOperationException) { return; }
    throw new Exception("Unsafe or incomplete installation accepted");
}
static (byte[] Zip, Payload Payload, Dictionary<string, byte[]> Files) Fixture(string? extra = null, string profile = "s5a3")
{
    var files = new Dictionary<string, byte[]>
    {
        ["DNF90Launcher.exe"] = "MZ root fixture"u8.ToArray(),
        ["launcher.id"] = Encoding.UTF8.GetBytes(PortableCache.Marker + "\n"),
        ["app/DNF90.exe"] = "MZ GUI fixture"u8.ToArray(),
        ["app/DNF90.Core.exe"] = Encoding.UTF8.GetBytes("MZ core fixture with embedded ServerProfile=" + profile),
        ["app/flutter_windows.dll"] = "MZ engine fixture"u8.ToArray(),
        ["app/data/app.so"] = "app fixture"u8.ToArray(),
        ["app/data/icudtl.dat"] = "icu fixture"u8.ToArray(),
        ["SHA256SUMS.txt"] = "test inventory"u8.ToArray()
    };
    if (extra is not null) files[extra] = "untrusted fixture"u8.ToArray();
    using var output = new MemoryStream();
    using (var zip = new ZipArchive(output, ZipArchiveMode.Create, true))
        foreach (var (name, raw) in files) { using var entry = zip.CreateEntry(name).Open(); entry.Write(raw); }
    var bytes = output.ToArray();
    return (bytes, new("0.2.0", bytes.Length, Hash(bytes), files.ToDictionary(x => x.Key, x => new FileDigest(x.Value.Length, Hash(x.Value)))), files);
}

var root = Path.Combine(Path.GetTempPath(), "dnf90-portable-tests-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
var passed = 0;
void Test(string name, Action<string> action)
{
    var directory = Path.Combine(root, passed.ToString()); Directory.CreateDirectory(directory);
    action(directory); passed++; Console.WriteLine("PASS " + name);
}
var fixture = Fixture();
Prepared Prepare(string directory) => PortableCache.Prepare(new MemoryStream(fixture.Zip), fixture.Payload, directory);

Test("profile-builds-coexist-with-independent-cache-and-preferences", directory =>
{
    var native = Fixture(profile: "s5a9");
    var legacy = Prepare(directory);
    var current = PortableCache.Prepare(new MemoryStream(native.Zip), native.Payload, directory);
    Assert(legacy.Directory != current.Directory, "Profile builds shared a cache slot");
    var preferences = Path.Combine(legacy.Directory, "preferences.json");
    File.WriteAllText(preferences, "legacy preferences sentinel");
    File.WriteAllText(Path.Combine(current.Directory, "preferences.json"), "95 preferences sentinel");
    Assert(PortableCache.Prepare(new MemoryStream(), native.Payload, directory).Reused && Prepare(directory).Reused, "Profile builds did not retain separate receipts");
    Assert(File.ReadAllText(preferences) == "legacy preferences sentinel", "95 launch changed 90 preferences");
    Assert(File.ReadAllBytes(Path.Combine(current.Directory, "app/DNF90.Core.exe")).SequenceEqual(native.Files["app/DNF90.Core.exe"]), "95 core replaced by legacy seed");
});

Test("local-root-ownership-and-write-probe", directory =>
{
    var data = RootLocationGuard.Validate(directory, true, 0);
    Assert(data == Path.Combine(directory, ".purplemagic"), "Wrong data root");
    Assert((File.GetAttributes(data) & FileAttributes.Hidden) == 0, "Data directory hidden");
    Assert(File.Exists(Path.Combine(data, ".data-root.json")) && Directory.GetFiles(data).Length == 1, "Probe left residue or marker missing");
    Assert(RootLocationGuard.Validate(directory, true, 0) == data, "Existing owned root not reused");
    File.WriteAllText(Path.Combine(data, ".data-root.json"), "{\"format\":2,\"product\":\"foreign\"}");
    Reject(() => RootLocationGuard.Validate(directory, true, 0));
    Assert(File.ReadAllText(Path.Combine(data, ".data-root.json")).Contains("foreign"), "Unknown marker overwritten");
});
Test("root-guard-negative-locations", directory =>
{
    foreach (var name in new[] { "Rar$EXa999", "7z123", "Temp1_client", "360zip12", "HaoZipTemp1", "BZ123", "WZ123", "BNZ.1" }) {
        var archive = Path.Combine(directory, name); Directory.CreateDirectory(archive);
        Reject(() => RootLocationGuard.Validate(archive, true, 0));
        Assert(!Directory.Exists(Path.Combine(archive, ".purplemagic")), "Archive root mutated");
    }
    Reject(() => RootLocationGuard.Validate(directory, false, 0)); // fixture is below real TEMP
    Reject(() => RootLocationGuard.Validate(@"\\server\share", true, 0));
    foreach (var folder in new[] { Environment.SpecialFolder.Windows, Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86 }) {
        var path = Environment.GetFolderPath(folder);
        if (path.Length > 0) Reject(() => RootLocationGuard.Validate(path, false, 0));
    }
    Reject(() => RootLocationGuard.Validate(directory, true, long.MaxValue));
    Assert(!Directory.Exists(Path.Combine(directory, ".purplemagic")), "Rejected root mutated");
    if (!RootLocationGuard.LongPathsEnabled) {
        var longRoot = Path.Combine(directory, new string('x', 116)); Directory.CreateDirectory(longRoot);
        Reject(() => RootLocationGuard.Validate(longRoot, true, 0));
    }
});
Test("unknown-local-data-never-adopted", directory =>
{
    var data = Path.Combine(directory, ".purplemagic"); File.WriteAllText(data, "user file");
    Reject(() => RootLocationGuard.Validate(directory, true, 0));
    Assert(File.ReadAllText(data) == "user file", "Occupied file overwritten");
    File.Delete(data); Directory.CreateDirectory(data); File.WriteAllText(Path.Combine(data, "user.txt"), "keep");
    Reject(() => RootLocationGuard.Validate(directory, true, 0));
    Assert(Directory.GetFiles(data).Length == 1, "Unknown data directory adopted");
});
Test("same-prefix-different-full-digest-refused", directory =>
{
    var installed = Prepare(directory);
    Assert(Path.GetFileName(installed.Directory) == fixture.Payload.Sha256[..16], "Slot is not 16 hex");
    var collision = fixture.Payload with { Sha256 = fixture.Payload.Sha256[..16] + new string(fixture.Payload.Sha256[16] == 'a' ? 'b' : 'a', 48) };
    var marker = File.ReadAllBytes(Path.Combine(installed.Directory, ".portable.json"));
    Reject(() => PortableCache.Prepare(new MemoryStream(), collision, directory));
    Assert(marker.SequenceEqual(File.ReadAllBytes(Path.Combine(installed.Directory, ".portable.json"))), "Collision changed identity");
});

Test("exact-first-extraction", directory =>
{
    var result = Prepare(directory);
    Assert(!result.Reused, "First extraction reported reused");
    foreach (var (name, raw) in fixture.Files)
        Assert(File.ReadAllBytes(Path.Combine(result.Directory, name)).SequenceEqual(raw), "Extracted bytes differ");
});
Test("repeated-entry-preserves-updated-app", directory =>
{
    var result = Prepare(directory);
    var exe = Path.Combine(result.Directory, "app", "DNF90.exe");
    File.WriteAllText(exe, "MZ later signed release fixture");
    var reused = PortableCache.Prepare(new MemoryStream(), fixture.Payload, directory);
    Assert(reused.Reused && File.ReadAllText(exe).Contains("later signed"), "Seed overwrote updated app");
});
Test("corrupt-seed-refused-before-installation", directory =>
{
    var bad = fixture.Zip.ToArray(); bad[^1] ^= 1;
    Reject(() => PortableCache.Prepare(new MemoryStream(bad), fixture.Payload, directory));
    Assert(!Directory.Exists(Path.Combine(directory, fixture.Payload.Sha256[..16])), "Corrupt package installed");
});
Test("corrupt-bootstrap-not-repaired-over-user-data", directory =>
{
    var result = Prepare(directory); var file = Path.Combine(result.Directory, "DNF90Launcher.exe");
    File.WriteAllText(file, "corrupt fixture"); Reject(() => Prepare(directory));
    Assert(File.ReadAllText(file) == "corrupt fixture", "Damaged bootstrap silently overwritten");
});
Test("unrecognized-directory-untouched", directory =>
{
    var other = Path.Combine(directory, fixture.Payload.Sha256[..16]); Directory.CreateDirectory(other);
    File.WriteAllText(Path.Combine(other, "user.txt"), "preserve"); Reject(() => Prepare(directory));
    Assert(Directory.GetFileSystemEntries(other).Length == 1, "Unknown directory was modified");
});
Test("interrupted-stage-never-used", directory =>
{
    var stage = Path.Combine(directory, fixture.Payload.Sha256[..16] + ".stage-0123456789ab"); Directory.CreateDirectory(stage);
    File.WriteAllText(Path.Combine(stage, "evidence"), "incomplete");
    Assert(!Prepare(directory).Reused && File.Exists(Path.Combine(stage, "evidence")), "Incomplete stage reused or deleted");
});
Test("missing-app-does-not-downgrade", directory =>
{
    var result = Prepare(directory);
    File.Delete(Path.Combine(result.Directory, "app/DNF90.exe"));
    Reject(() => Prepare(directory));
    Assert(!File.Exists(Path.Combine(result.Directory, "app/DNF90.exe")), "Missing app silently restored to seed");
});
Test("pending-update-remains-owned-by-bootstrap", directory =>
{
    var result = Prepare(directory);
    File.WriteAllText(Path.Combine(result.Directory, ".launcher-update.json"), "pending transaction fixture");
    Directory.Move(Path.Combine(result.Directory, "app"), Path.Combine(result.Directory, "previous-fixture"));
    Assert(Prepare(directory).Reused, "Recovery entry was blocked");
    Assert(!Directory.Exists(Path.Combine(result.Directory, "app")), "Portable host interfered with update recovery");
});
foreach (var name in new[] { "../outside", "app/CON.txt", "app/DNF90.EXE", "app/../outside", "private.key" })
{
    var bad = Fixture(name);
    Test("unsafe-path-" + passed, directory => Reject(() => PortableCache.Prepare(new MemoryStream(bad.Zip), bad.Payload, directory)));
}
Test("concurrent-prepare-one-installation", directory =>
{
    var results = Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() => Prepare(directory)))).GetAwaiter().GetResult();
    Assert(results.Count(x => !x.Reused) == 1 && results.Select(x => x.Directory).Distinct().Count() == 1, "Concurrent install conflict");
});
Test("corrupt-metadata-preserves-user-and-updated-app", directory =>
{
    var result = Prepare(directory);
    var marker = Path.Combine(result.Directory, ".portable.json");
    var app = Path.Combine(result.Directory, "app/DNF90.exe");
    var prefs = Path.Combine(result.Directory, "preferences.json");
    File.WriteAllText(app, "updated application"); File.WriteAllText(prefs, "user configuration");
    foreach (var corrupt in new[] { "{bad json", "null", "" }) {
        File.WriteAllText(marker, corrupt);
        try { Prepare(directory); throw new Exception("corrupt metadata accepted"); }
        catch (PortableMetadataException e) { Assert(PortableErrors.Describe(e).Contains(".portable.json"), "missing safe metadata error"); }
        Assert(File.ReadAllText(marker) == corrupt && File.ReadAllText(app) == "updated application" && File.ReadAllText(prefs) == "user configuration", "metadata failure destroyed user state");
    }
});
Test("sharing-retry-is-bounded-and-exponential", directory =>
{
    var delays = new List<int>(); var attempts = 0;
    try {
        PortableCache.MoveWithRetry(directory, directory + "-destination", (_, _) => {
            attempts++; throw new IOException("fixture lock", unchecked((int)0x80070020));
        }, delays.Add);
        throw new Exception("permanent lock accepted");
    } catch (IOException e) { Assert((e.HResult & 0xffff) == 32, "lost native error"); }
    Assert(attempts == 6 && delays.SequenceEqual(new[] { 100, 200, 400, 800, 1600 }), "expected initial attempt plus exactly five exponential retries");
    attempts = 0;
    try {
        PortableCache.MoveWithRetry(directory, directory + "-destination", (_, _) => {
            attempts++; throw new IOException("fixture disk full", unchecked((int)0x80070070));
        }, _ => throw new Exception("non-transient error retried"));
    } catch (IOException) { }
    Assert(attempts == 1, "disk-full failure must not enter sharing retry loop");
});
if (OperatingSystem.IsWindows()) Test("native-directory-lock-retry", directory =>
{
    var source = Path.Combine(directory, "stage"); var target = Path.Combine(directory, "installed");
    Directory.CreateDirectory(source); File.WriteAllText(Path.Combine(source, "verified"), "payload");
    using var locked = NativeDirectoryLock.Open(source, 0x80000000, 3, IntPtr.Zero, 3, 0x02000000, IntPtr.Zero);
    Assert(!locked.IsInvalid, "fixture could not acquire real Windows directory lock");
    var retries = 0;
    PortableCache.MoveWithRetry(source, target, delay: _ => { retries++; locked.Dispose(); });
    Assert(retries == 1 && !Directory.Exists(source) && File.ReadAllText(Path.Combine(target, "verified")) == "payload", "real sharing lock did not retry safely");
});
Test("portable-errors-keep-code-without-secrets", directory =>
{
    foreach (var (code, expected) in new[] { (112, "空间不足"), (225, "安全软件"), (32, "占用"), (33, "占用"), (5, "权限") }) {
        var error = new System.ComponentModel.Win32Exception(code, "password=SECRET C:/Users/PRIVATE raw command");
        Assert(PortableErrors.Describe(error).Contains(expected) && PortableErrors.Describe(error).Contains(code.ToString()), "portable classification lost code or advice");
        PortableErrors.WriteLog(error, directory);
        var log = File.ReadAllText(Path.Combine(directory, "portable-last-error.log"));
        Assert(!log.Contains("SECRET") && !log.Contains("PRIVATE") && !log.Contains("raw command"), "raw error leaked to local log");
    }
});
Console.WriteLine($"{passed} portable checks passed; temporary fixtures only; no UI/game/network.");

internal static class NativeDirectoryLock
{
    [System.Runtime.InteropServices.DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    internal static extern Microsoft.Win32.SafeHandles.SafeFileHandle Open(string name, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);
}
