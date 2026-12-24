using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
using ServerS5A3;
using Dnf90.Launcher.Diagnostics;
using Dnf90.Launcher.Doctor;
#if ANTICHEAT
using Dnf90.Launcher.AntiCheat;
#endif

namespace Dnf90.Launcher;

public sealed class LauncherEngine : IDisposable
{
    public const string VersionText = "1.2.3";
    public const string ContentCapabilitiesHeader = "X-DNF90-Content-Capabilities";
    public const string ContentCapabilities = "native-plugins-v1";
    private readonly PlayerProfile root;
    private readonly string stateRoot;
    private readonly bool legacySingleFileEntry;
    private readonly string? previousUpdateFailure;
    private readonly BundleOutcome? previousUpdateOutcome;
    private readonly SemaphoreSlim operation = new(1, 1);
    private CancellationTokenSource? download;
    private Bootstrap? bootstrap;
    private byte[]? envelope;
    private Preferences preferences = new();
    private readonly DownloadSession downloadSession = new();
    private bool forceRefreshNextDownload;
    private long downloadBytesPerSec;
    private string activeDownloadChannel = "";
    private ContentFile[] plan = [];
    private string clientVersion = "";
    private bool clientDirectoryValid;
    private readonly List<(string Account, Process Process)> games = [];
#if ANTICHEAT
    private readonly List<AntiCheatSession> protectedGames = [];
    private readonly object guardLock = new();
    private readonly CancellationTokenSource guardLifetime = new();
    private bool guardClosing;
#endif
    private readonly DiagnosticService diagnostics;
    private readonly DoctorService doctor = new();
    private readonly DoctorFixer doctorFixer = new();
    private DiagnosticGrant? doctorGrant;
    private Process? doctorGame;
    private string? recentFailure;
    public event Action<State>? Changed;
    private State state = new("ready", "正在读取本机设置…", 0, 0, 0, false, false, false, "本服批准源", "", new(), []);
    public State State { get => state with { Diagnostics = diagnostics?.Status, Doctor = doctor.Latest }; private set => state = value; }
    private PlayerProfile Profile => bootstrap?.Profile ?? root;
    private string LocalDirectMessage => $"本机直连模式（127.0.0.1:{Profile.BootstrapPort}），启动服务端后即可登录。";
    public LauncherEngine(PlayerProfile trusted, string dataDirectory)
        : this(trusted, dataDirectory, LauncherPaths.ResolveFromAppDirectory(AppContext.BaseDirectory, LauncherBuild.Flavor)) { }

    internal LauncherEngine(PlayerProfile trusted, string dataDirectory, LauncherPaths paths, Func<string>? legacyAppDataRoot = null)
    {
        legacySingleFileEntry = paths.IsLegacyAppDataInstall;
        root = trusted; stateRoot = dataDirectory; SafeFiles.NoLinks(stateRoot); Directory.CreateDirectory(stateRoot);
        root.ValidateClientProfile();
        root.ValidateDownloadTransportPolicy();
        root.ValidateCloudDownloadHosts();
        root.AntiCheat?.Validate();
        var file = Path.Combine(stateRoot, "preferences.json");
        if (!File.Exists(file) && !root.ClientSpec.IsS5A9) preferences = LegacyPreferencesMigration.Import(paths, file, LauncherBuild.Flavor, legacyAppDataRoot);
        if (File.Exists(file)) preferences = JsonSerializer.Deserialize(File.ReadAllBytes(file), WireJson.Default.Preferences) ?? new();
        var normalizedDownloadPreference = NormalizeDownloadSourcePreference(preferences);
        if (normalizedDownloadPreference != preferences)
        {
            preferences = normalizedDownloadPreference;
            SafeFiles.Atomic(file, JsonSerializer.SerializeToUtf8Bytes(preferences, WireJson.Default.Preferences));
        }
        if (preferences.Diagnostics is { Enabled: true, HasConsent: false, ConsentVersion: > 0 } legacy) {
            preferences = preferences with { Diagnostics = legacy with { Enabled = false } };
            SafeFiles.Atomic(file, JsonSerializer.SerializeToUtf8Bytes(preferences, WireJson.Default.Preferences));
        }
        var previousDirectory = preferences.ClientDirectory;
        var detected = ClientDirectoryDiscovery.Find(preferences.ClientDirectory, root.DefaultClientDirectory,
            AppContext.BaseDirectory, Environment.GetEnvironmentVariable(ClientDirectoryDiscovery.LaunchDirectoryVariable), Environment.CurrentDirectory, root.ClientSpec);
        var discovered = detected != "" && !detected.Equals(preferences.ClientDirectory, StringComparison.OrdinalIgnoreCase);
        if (discovered)
        {
            preferences = preferences with { ClientDirectory = detected };
            SafeFiles.Atomic(file, JsonSerializer.SerializeToUtf8Bytes(preferences, WireJson.Default.Preferences));
        }
        clientDirectoryValid = preferences.ClientDirectory != "" && ClientDirectoryDiscovery.IsValidStructure(preferences.ClientDirectory, root.ClientSpec);
        var cached = Path.Combine(stateRoot, "bootstrap.json");
        if (!root.IsLocalDirect && File.Exists(cached)) { envelope = File.ReadAllBytes(cached); bootstrap = Trust.Verify(envelope, root); }
        RefreshClientVersion();
        var install = Path.GetDirectoryName(Path.GetFullPath(AppContext.BaseDirectory).TrimEnd(Path.DirectorySeparatorChar))!;
        previousUpdateFailure = BundleInstaller.PreviousFailure(install);
        previousUpdateOutcome = BundleInstaller.ReadOutcome(install);
        diagnostics = new(stateRoot);
        diagnostics.Changed += () => Changed?.Invoke(State);
        doctor.Changed += () => Changed?.Invoke(State);
        diagnostics.Configure(preferences.Diagnostics ?? new(), preferences.ClientDirectory, Profile.PvfSha256, bootstrap?.Sequence ?? 0, Profile, bootstrap?.Content?.Version, bootstrap?.Content?.SourceId);
        var startupMessage = root.IsLocalDirect ? LocalDirectMessage : previousUpdateFailure ??
            (discovered
                ? (!string.IsNullOrWhiteSpace(previousDirectory) ? $"已自动定位客户端子目录：{Path.GetFileName(detected)}。" : "已自动识别客户端目录。")
                : preferences.ClientDirectory == ""
                    ? "请选择客户端目录，检查更新后登录。"
                    : clientDirectoryValid
                        ? "客户端目录已就绪。"
                        : ClientDirectoryDiscovery.DescribeInvalid(ClientDirectoryDiscovery.Resolve(preferences.ClientDirectory, spec: Profile.ClientSpec)));
        Emit("ready", startupMessage +
            (clientDirectoryValid ? " " + ClientDirectoryDiscovery.Warnings(preferences.ClientDirectory) : ""));
    }
    private void Emit(string phase, string message, long current = 0, long total = 0)
    {
        var busy = phase is "checking" or "downloading" or "installing" or "logging-in" or "resetting";
        State = new(phase, message, total == 0 ? 0 : Math.Clamp((double)current / total, 0, 1), current, total,
            !busy && phase != "paused" && plan.Length == 0 && clientDirectoryValid && SupportsContent(Profile), plan.Length != 0,
            bootstrap?.Launcher is { } b && b.BuildFlavor == LauncherBuild.Flavor && System.Version.Parse(b.Version) > System.Version.Parse(VersionText),
            Profile.IsLocalDirect ? "本机直连" : bootstrap?.Content?.SourceId ?? "本服批准源", bootstrap?.Content?.Version ?? "", preferences, bootstrap?.News ?? []) { DownloadBytesPerSec = phase == "downloading" ? downloadBytesPerSec : 0, ActiveDownloadChannel = activeDownloadChannel, UpdatesEnabled = !Profile.IsLocalDirect, ClientVersion = clientVersion, ServerProfile = Profile.ClientSpec.Id, RegistrationEnabled = !Profile.ClientSpec.IsS5A9 || !string.IsNullOrEmpty(Profile.RegistrationUrl), PasswordChangeEnabled = !Profile.ClientSpec.IsS5A9, QQBindingEnabled = root.EnableQQBinding, RequireQQBinding = Profile.RequireQQBinding, AntiCheatEnabled = LauncherBuild.AntiCheat && Profile.AntiCheat is { Enabled: true }, LegacySingleFileEntry = legacySingleFileEntry };
        Changed?.Invoke(State);
    }
    private void RefreshClientVersion() => clientVersion = InstalledClientVersion.Read(preferences.ClientDirectory, root, bootstrap);
    public void Pause() { forceRefreshNextDownload = true; download?.Cancel(); }
    private DownloadEngineOptions DownloadOptions(Action<DownloadProgress>? progress = null) => new()
    {
        SourcePreference = preferences.DownloadSourcePreference,
        UseSystemProxyForCloud = preferences.UseSystemProxyForCloudDownload,
        ForceInitialRefresh = forceRefreshNextDownload,
        Progress = progress,
        Summary = diagnostics.DownloadTransfer
    };
    private void DownloadProgress(DownloadProgress progress, long total, string? message = null)
    {
        downloadBytesPerSec = progress.BytesPerSecond; activeDownloadChannel = progress.Channel;
        Emit("downloading", message ?? "正在下载 " + progress.File, progress.Bytes, total);
    }
    private static Preferences NormalizeDownloadSourcePreference(Preferences value) =>
        value.DownloadSourcePreference == "auto" ? value : value with { DownloadSourcePreference = "auto" };

    // Pause first, then join the active operation before changing options or releasing its transaction.
    public Task UseBackupDownload() => SwitchDownloadRoute();
    public async Task SwitchDownloadRoute()
    {
        var phase = State.Phase;
        if (phase is not ("downloading" or "paused" or "error") || !State.HasUpdate && !State.HasLauncherUpdate)
            throw new InvalidOperationException("当前没有可切换的下载。");
        Pause();
        await operation.WaitAsync();
        try {
            var slot = downloadSession.SwitchAutomaticRoute();
            Emit(plan.Length > 0 ? "paused" : "ready", slot == "backup" ? "已临时切换到备用线路，正在重试。" : "已临时切换到主线路，正在重试。", State.Downloaded, State.Total);
        } finally { operation.Release(); }
    }
    internal static bool SupportsContent(PlayerProfile profile) =>
        (string.IsNullOrEmpty(profile.MinimumLauncherVersion) ||
         System.Version.Parse(VersionText) >= System.Version.Parse(profile.MinimumLauncherVersion)) &&
        (profile.ClientSpec.IsS5A9 || NativeChannelHistory.SupportsProfile(profile));
    internal static void RequireContentSupport(PlayerProfile profile)
    {
        if (!SupportsContent(profile)) throw new InvalidOperationException("请先更新登录器，再安装资源或登录游戏。");
    }
    public void ReportHealthy(string path)
    {
        var install = Path.GetDirectoryName(Path.GetFullPath(AppContext.BaseDirectory).TrimEnd(Path.DirectorySeparatorChar))!;
        var full = Path.GetFullPath(path); var work = Path.GetDirectoryName(full)!;
        if (Path.GetFileName(full) != "ready" || Path.GetDirectoryName(work) != Path.Combine(install, ".updates") || !Guid.TryParseExact(Path.GetFileName(work), "N", out _)) throw new InvalidDataException("就绪回执路径无效。");
        SafeFiles.NoLinks(full);
        var job = JsonSerializer.Deserialize(File.ReadAllBytes(Path.Combine(install, ".launcher-update.json")), WireJson.Default.BundleJob);
        if (job?.Work != work || job.Phase != "candidate-installed") throw new InvalidDataException("就绪回执与更新事务不匹配。");
        SafeFiles.Atomic(full, "ready"u8.ToArray());
    }
    public async Task<bool> UpdateLauncher(int uiPid)
    {
        if (!await operation.WaitAsync(0)) throw new InvalidOperationException("已有操作正在进行。");
        try { return await UpdateLauncherCore(uiPid); }
        catch (OperationCanceledException) { forceRefreshNextDownload = true; Emit("ready", "登录器更新已取消，可手动重试。"); return false; }
        catch { forceRefreshNextDownload = true; Emit("error", "登录器更新未完成，请查看提示。"); throw; }
        finally { download = null; operation.Release(); }
    }
    private async Task<bool> UpdateLauncherCore(int uiPid)
    {
        RequireNoGames();
        var release = bootstrap?.Launcher ?? throw new InvalidOperationException("尚未发布登录器更新。");
        LauncherBuild.RequireFlavor(release.BuildFlavor);
        if (System.Version.Parse(release.Version) <= System.Version.Parse(VersionText)) throw new InvalidOperationException("当前登录器已是最新版本。");
        var app = Path.GetFullPath(AppContext.BaseDirectory).TrimEnd(Path.DirectorySeparatorChar);
        var install = Path.GetDirectoryName(app)!; BundleInstaller.ValidateRoot(install);
        if (Path.GetFileName(app) != "app") throw new InvalidDataException("请从完整安装目录启动登录器。");
        using var ui = Process.GetProcessById(uiPid);
        if (!Path.GetFullPath(ui.MainModule!.FileName).Equals(Path.Combine(app, "DNF90.exe"), StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("登录器父进程不匹配。");
        var work = Path.Combine(install, ".updates", Guid.NewGuid().ToString("N")); SafeFiles.NoLinks(work); Directory.CreateDirectory(work);
        var package = Path.Combine(work, "bundle.zip"); using var api = new PlayerApi(root); api.Http.Timeout = Timeout.InfiniteTimeSpan;
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(30)); download = timeout;
        Emit("downloading", "正在下载登录器完整更新包…", 0, release.Size);
        using var delivery = new LauncherBundleDownloader(root, DownloadOptions(p => DownloadProgress(p, release.Size, "正在下载登录器完整更新包…")), downloadSession, root.RequiresCloudRedirect(bootstrap?.Profile), root.EffectiveCloudDownloadHosts(bootstrap?.Profile));
        var cachedPackage = await delivery.Download(release, Path.Combine(stateRoot, "bundle-downloads"), null, timeout.Token);
        forceRefreshNextDownload = false;
        File.Copy(cachedPackage, package, false);
        download = null;
        RequireNoGames();
        using var own = Process.GetCurrentProcess();
        var job = new BundleJob(install, package, Convert.ToBase64String(envelope!), ui.Id, ui.StartTime.ToUniversalTime().Ticks, own.Id, own.StartTime.ToUniversalTime().Ticks, work, "downloaded");
        var jobFile = Path.Combine(work, "job.json"); SafeFiles.Atomic(jobFile, JsonSerializer.SerializeToUtf8Bytes(job, WireJson.Default.BundleJob));
        var helper = Path.Combine(install, "update-helper.exe"); SafeFiles.NoLinks(helper); File.Copy(Environment.ProcessPath!, helper, true);
        var start = new ProcessStartInfo(helper) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = install };
        start.ArgumentList.Add("--apply-bundle"); start.ArgumentList.Add(jobFile);
        using var helperProcess = Process.Start(start) ?? throw new InvalidOperationException("更新助手启动失败。");
        Emit("installing", "登录器更新已准备完成，正在重启…");
        return true;
    }
    public async Task<bool> AutomaticUpdate(int uiPid)
    {
        if (!await operation.WaitAsync(0)) throw new InvalidOperationException("已有操作正在进行。");
        try
        {
            if (Profile.IsLocalDirect) { Emit("ready", LocalDirectMessage); return false; }
            // Keep the existing AutoCheck preference so an explicit opt-out survives upgrades.
            if (!preferences.AutoCheck) return false;
            RequireNoGames();
            await RefreshMetadata();
            if (State.HasLauncherUpdate)
            {
                // A failed replacement must not cause an automatic restart/rollback loop.
                if (BundleInstaller.SuppressAutomaticRetry(previousUpdateOutcome, bootstrap!.Launcher!.Version)) { Emit("ready", previousUpdateFailure!); return false; }
                return await UpdateLauncherCore(uiPid);
            }
            await PlanContent();
            await InstallContent();
            return false;
        }
        catch (OperationCanceledException)
        {
            forceRefreshNextDownload = true;
            Emit(State.HasUpdate && !State.HasLauncherUpdate ? "paused" : "ready", "自动更新已暂停，可手动重试。", State.Downloaded, State.Total);
            return false;
        }
        catch { forceRefreshNextDownload = true; Emit("error", "自动更新未完成，可手动重试。", State.Downloaded, State.Total); throw; }
        finally { download = null; operation.Release(); }
    }
    public async Task SavePreferences(Preferences value)
    {
        if (!await operation.WaitAsync(0)) throw new InvalidOperationException("当前操作完成后再修改设置。");
        try
        {
            value = NormalizeDownloadSourcePreference(value);
            new DownloadEngineOptions { SourcePreference = value.DownloadSourcePreference }.Validate();
            if (value.Diagnostics?.ProblemType is not (null or "auto" or "quests" or "interaction" or "connection" or "performance")) throw new InvalidDataException("诊断问题类型无效。");
            if (value.Diagnostics is { AttachCrashDebugger: true, HasConsent: false }) throw new InvalidOperationException("请先阅读并同意闪退抓栈说明。");
            if (value.Account.Length > 64 || value.ClientDirectory.Length > 1000) throw new InvalidDataException("设置内容过长。");
            var effectiveDirectory = value.ClientDirectory;
            ClientDirectoryResolution? resolution = null;
            if (!string.IsNullOrWhiteSpace(effectiveDirectory))
            {
                resolution = ClientDirectoryDiscovery.Resolve(effectiveDirectory, spec: Profile.ClientSpec);
                if (resolution.IsValid) effectiveDirectory = resolution.Path;
            }
            var directoryChanged = !effectiveDirectory.Equals(preferences.ClientDirectory, StringComparison.OrdinalIgnoreCase);
            preferences = value with { ClientDirectory = effectiveDirectory, Account = value.RememberAccount ? value.Account : "" };
            clientDirectoryValid = resolution?.IsValid ?? false;
            SafeFiles.Atomic(Path.Combine(stateRoot, "preferences.json"), JsonSerializer.SerializeToUtf8Bytes(preferences, WireJson.Default.Preferences));
            diagnostics.Configure(preferences.Diagnostics ?? new(), preferences.ClientDirectory, Profile.PvfSha256, bootstrap?.Sequence ?? 0, Profile, bootstrap?.Content?.Version, bootstrap?.Content?.SourceId);
            if (directoryChanged) { plan = []; await Task.Run(RefreshClientVersion); }
            var savedMessage = resolution?.Kind == ClientDirectoryResolutionKind.AutoResolvedSubdirectory
                ? $"已自动定位客户端子目录：{Path.GetFileName(effectiveDirectory)}。"
                : (directoryChanged && resolution is not null && !resolution.IsValid
                    ? ClientDirectoryDiscovery.DescribeInvalid(resolution)
                    : "设置已保存。");
            Emit("ready", savedMessage + (clientDirectoryValid ? " " + ClientDirectoryDiscovery.Warnings(effectiveDirectory) : ""));
        }
        finally { operation.Release(); }
    }
    public Task<ConfigurationReset> ResetGameConfiguration(bool confirmed) =>
        ResetGameConfiguration(confirmed, () => GameConfiguration.Reset(confirmed, Profile.ClientSpec));

    internal async Task<ConfigurationReset> ResetGameConfiguration(bool confirmed, Func<ConfigurationReset> reset)
    {
        if (!confirmed) throw new InvalidOperationException("请先确认重置本机游戏配置。");
        if (!await operation.WaitAsync(0)) throw new InvalidOperationException("当前操作完成后再重置游戏配置。");
        try
        {
            Emit("resetting", "正在备份并重置本机游戏配置…");
            var result = reset();
            Emit("ready", result.Reset ? "本机游戏配置已备份并重置，请重新登录。" : "未发现本机游戏配置，无需重置。");
            return result;
        }
        catch { Emit("error", "游戏配置未重置，请查看提示。"); throw; }
        finally { operation.Release(); }
    }

    public async Task Check()
    {
        if (!await operation.WaitAsync(0)) throw new InvalidOperationException("已有操作正在进行。");
        try { await CheckCore(); }
        catch { Emit("error", "检查未完成，可重试或查看错误提示。"); throw; }
        finally { operation.Release(); }
    }
    private async Task CheckCore()
    {
        if (Profile.IsLocalDirect) { Emit("ready", LocalDirectMessage); return; }
        await RefreshMetadata();
        await PlanContent();
    }
    private async Task RefreshMetadata()
    {
        var metadataClock = Stopwatch.StartNew();
        Emit("checking", "正在读取本服签名发布信息…");
        using var api = new PlayerApi(root);
        api.Http.Timeout = TimeSpan.FromSeconds(90);
        using var metadataTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var traceId = "http-" + Guid.NewGuid().ToString("N")[..16];
        using var metadataRequest = new HttpRequestMessage(HttpMethod.Get, root.ApiUrl.TrimEnd('/') + LauncherBuild.ChannelPath + "bootstrap.json");
        metadataRequest.Headers.TryAddWithoutValidation("X-PurpleMagic-Trace", traceId);
        metadataRequest.Headers.TryAddWithoutValidation(ContentCapabilitiesHeader, ContentCapabilities);
        using var response = await api.Http.SendAsync(metadataRequest, HttpCompletionOption.ResponseHeadersRead, metadataTimeout.Token);
        var serverDate = response.Headers.Date?.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
        diagnostics.RecordHttpTrace(new(traceId, "bootstrap_metadata", (int)response.StatusCode, Math.Round(metadataClock.Elapsed.TotalMilliseconds, 3), DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ"), Stopwatch.GetTimestamp(), serverDate));
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound && bootstrap is null)
        {
            plan = []; Emit("ready", "后台更新服务尚未部署；登录使用现有本服兼容配置。"); return;
        }
        response.EnsureSuccessStatusCode();
        await using var input = await response.Content.ReadAsStreamAsync(metadataTimeout.Token); using var output = new MemoryStream(); var buffer = new byte[8192]; int read;
        while ((read = await input.ReadAsync(buffer, metadataTimeout.Token)) != 0) { if (output.Length + read > Trust.MaxMetadata) throw new InvalidDataException("发布数据超过限制。"); output.Write(buffer, 0, read); }
        var raw = output.ToArray(); var next = Trust.Verify(raw, root);
        if (bootstrap is not null && envelope is not null) Trust.CheckSequence(next, raw, bootstrap, envelope);
        SafeFiles.Atomic(Path.Combine(stateRoot, "bootstrap.json"), raw); bootstrap = next; envelope = raw;
        diagnostics.Configure(preferences.Diagnostics ?? new(), preferences.ClientDirectory, Profile.PvfSha256, bootstrap?.Sequence ?? 0, Profile, bootstrap?.Content?.Version, bootstrap?.Content?.SourceId);
        diagnostics.Event("metadata_verified", metadataClock.Elapsed.TotalMilliseconds, bootstrap?.Sequence);
        Emit("checking", "发布信息已验证。");
    }
    private string EnsureValidClientDirectory()
    {
        var resolved = ClientDirectoryDiscovery.Resolve(preferences.ClientDirectory, spec: Profile.ClientSpec);
        if (resolved.IsValid)
        {
            ClientDirectoryDiscovery.RequireWritable(resolved.Path, Profile.ClientSpec);
            clientDirectoryValid = true;
            if (!resolved.Path.Equals(preferences.ClientDirectory, StringComparison.OrdinalIgnoreCase))
            {
                preferences = preferences with { ClientDirectory = resolved.Path };
                SafeFiles.Atomic(Path.Combine(stateRoot, "preferences.json"), JsonSerializer.SerializeToUtf8Bytes(preferences, WireJson.Default.Preferences));
                diagnostics.Configure(preferences.Diagnostics ?? new(), preferences.ClientDirectory, Profile.PvfSha256, bootstrap?.Sequence ?? 0, Profile, bootstrap?.Content?.Version, bootstrap?.Content?.SourceId);
            }
            return resolved.Path;
        }
        plan = [];
        clientDirectoryValid = false;
        throw new InvalidOperationException(ClientDirectoryDiscovery.DescribeInvalid(resolved));
    }
    private async Task PlanContent()
    {
        if (bootstrap is null) return;
        if (!SupportsContent(Profile)) { plan = []; Emit("ready", "请先更新登录器，再安装资源或登录游戏。"); return; }
        if (preferences.ClientDirectory == "") { clientDirectoryValid = false; Emit("ready", "发布信息已更新，请先选择客户端目录。"); return; }
        var clientDirectory = EnsureValidClientDirectory();
        RequireNoGames();
        using var transaction = new FileTransaction(clientDirectory); transaction.Recover();
        await Task.Run(RefreshClientVersion);
        if (bootstrap.Content is { } content)
        {
            Emit("checking", "正在校验客户端资源…"); plan = await ContentUpdater.Plan(clientDirectory, content, CancellationToken.None, Path.Combine(stateRoot, "content-check.txt"));
            Emit("ready", plan.Length == 0 ? "客户端资源与本服批准版本一致。" : $"发现 {plan.Length} 个待更新文件，请点击安装更新。");
        }
        else { plan = []; await GameContract.VerifyClient(clientDirectory, Profile); Emit("ready", "客户端兼容校验通过；后台尚未发布资源更新。"); }
    }
    public async Task UpdateContent()
    {
        if (!await operation.WaitAsync(0)) throw new InvalidOperationException("已有操作正在进行。");
        try
        {
            EnsureValidClientDirectory(); RequireNoGames(); await CheckCore(); await InstallContent();
        }
        catch (OperationCanceledException) { forceRefreshNextDownload = true; Emit("paused", "下载已暂停，点击继续会保留已下载的断点。", State.Downloaded, State.Total); }
        catch (Exception error) { forceRefreshNextDownload = true; diagnostics.Failure("update_error", error); Emit("error", "更新未完成，已保留当前版本与可恢复记录。", State.Downloaded, State.Total); throw; }
        finally { download = null; operation.Release(); }
    }
    private async Task InstallContent()
    {
        var updateClock = Stopwatch.StartNew();
        RequireContentSupport(Profile);
        if (bootstrap?.Content is not { } content || plan.Length == 0) return;
        var clientDirectory = EnsureValidClientDirectory();
        RequireNoGames();
        using var transaction = new FileTransaction(clientDirectory); transaction.Recover();
        using var client = ContentUpdater.Client(content); using var cancel = new CancellationTokenSource(TimeSpan.FromHours(6)); download = cancel;
        using var delivery = new LauncherBundleDownloader(root with { ApiUrl = content.Endpoint, CertificateSha256 = content.CertificateSha256 }, DownloadOptions(), downloadSession, root.RequiresCloudRedirect(bootstrap?.Profile), root.EffectiveCloudDownloadHosts(bootstrap?.Profile));
        var total = plan.Sum(ContentUpdater.TransferSize);
        await ContentUpdater.PrepareAll(client, content, plan, Path.Combine(stateRoot, "downloads"), transaction.Stage,
            progress => DownloadProgress(progress, total), cancel.Token, delivery);
        forceRefreshNextDownload = false;
        cancel.Token.ThrowIfCancellationRequested(); download = null; RequireNoGames();
        clientVersion = "";
        Emit("installing", "正在提交更新，保留恢复记录…", total, total);
        transaction.Commit(plan.Select(f => f.Path).ToArray(), envelope!); plan = [];
        await Task.Run(RefreshClientVersion);
        diagnostics.Event("update_complete", updateClock.Elapsed.TotalMilliseconds);
        Emit("ready", "更新完成，客户端资源已通过双重摘要校验。", total, total);
    }
    public async Task<LoginReply> AccountSecurity(string action, PasswordChange input)
    {
        if (Profile.ClientSpec.IsS5A9) throw new InvalidOperationException("此服务器请通过管理员提供的方式修改账号资料。");
        if (action is not ("binding-code" or "password")) throw new ArgumentException(nameof(action));
        if (action == "binding-code" && !root.EnableQQBinding) throw new InvalidOperationException("此登录器未启用 QQ 绑定功能。");
        if (!await operation.WaitAsync(0)) throw new InvalidOperationException("已有操作正在进行。");
        try {
            ValidateCredentials(new(input.Account, input.Password));
            if (action == "password") ValidateCredentials(new(input.Account, input.NewPassword));
            using var api = new PlayerApi(Profile);
            return await api.Submit(action, input.Account.Trim(), input.Password, Device(), input.NewPassword);
        } finally { operation.Release(); }
    }
    public async Task Register(Credentials input)
    {
        if (!await operation.WaitAsync(0)) throw new InvalidOperationException("已有操作正在进行。");
        try {
            ValidateCredentials(input); Emit("logging-in", "正在注册本服账号…");
            if (Profile.ClientSpec.IsS5A9) await NativeRegistration.Register(Profile, input.Account.Trim(), input.Password);
            else { using var api = new PlayerApi(Profile); await api.Submit("register", input.Account.Trim(), input.Password, Device()); }
            Emit("ready", "注册成功，请登录。");
        }
        catch { Emit("error", "注册未完成，请查看提示。"); throw; }
        finally { operation.Release(); }
    }
    public async Task Login(Credentials input)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        if (!await operation.WaitAsync(0)) throw new InvalidOperationException("已有操作正在进行。");
#if ANTICHEAT
        AntiCheatSession? guard = null;
#endif
        try
        {
            diagnostics.Event("login_started");
            var stageClock = Stopwatch.StartNew();
            RequireContentSupport(Profile);
            ValidateCredentials(input); Emit("checking", "正在验证客户端与本服版本…");
            var clientDirectory = EnsureValidClientDirectory();
            using var clientLock = new FileTransaction(clientDirectory);
            if (File.Exists(Path.Combine(clientDirectory, ".dnf90-update", "journal.json"))) RequireNoGames();
            clientLock.Recover();
            if (bootstrap?.Content is { } content)
            {
                plan = await ContentUpdater.Plan(clientDirectory, content, CancellationToken.None, Path.Combine(stateRoot, "content-check.txt"));
                if (plan.Length != 0) throw new InvalidOperationException("请先完成客户端资源更新。");
            }
            await GameContract.VerifyClient(clientDirectory, Profile);
            diagnostics.Event("client_verified", stageClock.Elapsed.TotalMilliseconds); stageClock.Restart();
            if (!Profile.ClientSpec.IsS5A9 && NativeGuildCompatibility.Prepare(clientDirectory, Profile))
                Emit("checking", "公会兼容补丁已应用，原版客户端已备份。");
            games.RemoveAll(g => HasProcessExited(g.Process));
            if (games.Any(g => g.Account.Equals(input.Account.Trim(), StringComparison.OrdinalIgnoreCase))) throw new InvalidOperationException("该账号已经启动，请使用另一个账号。");
            if (Profile.AntiCheat is { Enabled: true }) {
#if ANTICHEAT
                lock (guardLock) {
                    if (guardClosing) throw new InvalidOperationException("登录器已关闭。");
                    foreach (var finished in protectedGames.Where(g => g.Completed).ToArray()) { finished.Dispose(); protectedGames.Remove(finished); }
                }
                Emit("checking", "正在请求管理员授权以启动反作弊保护；退出登录器将结束本次游戏…");
                guard = await AntiCheatSession.Start(preferences.ClientDirectory, envelope, stateRoot, message => Emit("error", message), guardLifetime.Token);
                lock (guardLock) {
                    if (guardClosing) throw new InvalidOperationException("登录器已关闭。");
                    protectedGames.Add(guard);
                }
#else
                throw new InvalidOperationException("AC00：本服已要求反作弊保护，请使用 anticheat 发行包。");
#endif
            }
            var channels = await ChannelProbe.Check(Profile, m => Emit("checking", m));
            diagnostics.Event("channel_verified", stageClock.Elapsed.TotalMilliseconds, channels.ServerId); stageClock.Restart();
            Emit("logging-in", "正在验证账号…"); using var api = new PlayerApi(Profile, status => diagnostics.Event("account_http_response", number: status));
            var correlation = preferences.Diagnostics is { Enabled: true, HasConsent: true } ? Guid.NewGuid().ToString("N") : null;
            var reply = Profile.ClientSpec.IsS5A9 ? new LoginReply(true, null, null, null) : await api.Submit("login", input.Account.Trim(), input.Password, Device(), diagnosticCorrelationId: correlation);
            if (correlation is not null && !Profile.ClientSpec.IsS5A9) diagnostics.LoginContext(Profile, correlation, reply.Diagnostics);
            diagnostics.Event("account_verified", stageClock.Elapsed.TotalMilliseconds); stageClock.Restart();
            if (!Profile.ClientSpec.IsS5A9) NativeChannelHistory.Prepare(Profile, channels);
            var executable = Path.Combine(clientDirectory, Profile.ClientSpec.ExecutableName);
            var running = Process.GetProcessesByName(Profile.ClientSpec.ProcessName);
            try
            {
                if (!Profile.ClientSpec.IsS5A9 && running.Length >= 2) throw new InvalidOperationException("最多同时运行两个游戏客户端。");
                if (!Profile.ClientSpec.IsS5A9 && running.Length == 1) NativeClientGate.PrepareSecondClient(running[0], executable, Profile.ExeSha256);
            }
            finally { foreach (var process in running) process.Dispose(); }
            using var accountLaunch = Profile.ClientSpec.IsS5A9 ? new NativeAccountLaunch(Profile, input.Account.Trim()) : null;
            var start = new ProcessStartInfo(executable) { UseShellExecute = false, WorkingDirectory = clientDirectory, Arguments = Profile.ClientSpec.IsS5A9 ? ClientProfileSpec.NativeArguments(input.Account.Trim(), input.Password, Profile.GameHost, Profile.BootstrapPort) : GameContract.Arguments(reply.Token ?? "", Profile.GameHost, Profile.BootstrapPort) };
            Process game;
            string handoffMode;
            try
            {
#if ANTICHEAT
                handoffMode = guard is null ? "direct_child" : "anticheat_guard_child";
                game = guard is null ? Process.Start(start) ?? throw new InvalidOperationException("游戏启动失败，可能是客户端路径选择错误或缺少核心文件，请点击「更改」核对客户端目录。") : await guard.Launch(executable, start.Arguments);
#else
                handoffMode = "direct_child";
                game = Process.Start(start) ?? throw new InvalidOperationException("游戏启动失败，可能是客户端路径选择错误或缺少核心文件，请点击「更改」核对客户端目录。");
#endif
            }
            catch (Exception error) when (error is Win32Exception or FileNotFoundException or DirectoryNotFoundException || (error is InvalidOperationException && !HasChinese(error.Message)))
            {
                if (error is Win32Exception native) throw new InvalidOperationException(LaunchErrors.Win32(native.NativeErrorCode), native);
                throw new InvalidOperationException("游戏启动失败，可能是客户端路径选择错误或缺少核心文件，请点击「更改」选择包含完整游戏资源（如 ImagePacks2）的正确客户端目录。", error);
            }
            accountLaunch?.Started(game);
            games.Add((input.Account.Trim(), game));
            diagnostics.Track(game, executable, handoffMode);
            doctorGame = game; doctorGrant = reply.Diagnostics;
            diagnostics.Event("process_started", stageClock.Elapsed.TotalMilliseconds);
            preferences = preferences with { Account = preferences.RememberAccount ? input.Account.Trim() : "" };
            SafeFiles.Atomic(Path.Combine(stateRoot, "preferences.json"), JsonSerializer.SerializeToUtf8Bytes(preferences, WireJson.Default.Preferences));
            Emit("logging-in", "游戏进程已创建，正在等待客户端启动…");
            using var exitQueryHandle = TryOpenProcessForExitCode(game);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            try { await game.WaitForExitAsync(timeout.Token); }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested) { }
            catch (InvalidOperationException) { }
            if (HasProcessExited(game))
            {
                throw new InvalidOperationException(TryGetProcessExitCode(game, out var exitCode, exitQueryHandle)
                    ? LaunchErrors.EarlyExit(exitCode) : "游戏启动后提前退出，未能读取退出码。请导出本次诊断包交给管理员排查。");
            }
#if ANTICHEAT
            guard = null; // Ownership remains with the launcher until game/launcher exit.
#endif
            Emit("ready", channels.Message + " 客户端正在运行。");
        }
        catch (Exception error) { diagnostics.Failure("login_error", error); Emit("error", "登录未完成，请查看提示。"); throw; }
        finally {
#if ANTICHEAT
            guard?.Dispose();
#endif
            operation.Release();
        }
    }
    private void ValidateCredentials(Credentials input)
    { if (Profile.ClientSpec.IsS5A9) { ClientProfileSpec.ValidateNativeCredentials(input.Account.Trim(), input.Password); return; }
      if (input.Account.Trim().Length is < 1 or > 64 || input.Password.Length is < 1 or > 64) throw new InvalidDataException("账号或密码长度无效。"); }
    private static string Device()
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        using var machine = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Cryptography");
        var identity = machine?.GetValue("MachineGuid") as string ?? Environment.MachineName;
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("ServerS5A3:" + identity))).ToLowerInvariant();
    }
    private void RequireNoGames() => RequireNoGames(Profile.ClientSpec);
    public static void RequireNoGames(ClientProfileSpec? spec = null)
    {
        var processes = Process.GetProcessesByName((spec ?? ClientProfileSpec.Resolve(null)).ProcessName);
        try { if (processes.Length > 0) throw new InvalidOperationException("更新或恢复文件前请退出所有游戏客户端。"); }
        finally { foreach (var p in processes) p.Dispose(); }
    }
    public Task<DiagnosticExport> ExportDiagnostics(string sessionId, string target) => diagnostics.Export(sessionId, target);
    public Task ElevateDiagnostics(string sessionId) => diagnostics.Elevate(sessionId);
    public void RecordDiagnosticError(Exception error) { recentFailure = DoctorText.Clean(FormatUserError(error)); diagnostics.Failure("operation_error", error); }
    private DoctorContext DoctorContext() => new(Profile, preferences.ClientDirectory, stateRoot, bootstrap?.Content, diagnostics.Status,
        recentFailure ?? previousUpdateFailure, doctorGame is not null && !HasProcessExited(doctorGame) ? doctorGrant : null);
    public async Task<DoctorReport> RunDoctor(string? lastFailureStage = null, string? lastFailureCode = null)
    {
        if (!await operation.WaitAsync(0)) throw new InvalidOperationException("当前操作完成后再运行体检。");
        try {
            var context = DoctorContext();
            if (lastFailureStage is "login" or "update" or "launch" or "channel") {
                var code = System.Text.RegularExpressions.Regex.IsMatch(lastFailureCode ?? "", @"\A(?:C0[1-4]|G01|225|740|126|193|577|0x[0-9a-fA-F]{8})\z") ? lastFailureCode : "";
                var focus = code == "225" ? "03_security" : code is "C01" or "C02" or "C03" or "C04" or "G01" ? "09_channel" : code is "126" or "193" ? "05_runtime" : lastFailureStage == "update" ? "02_files" : "12_recent";
                context = context with { FocusedCheck = focus, RecentFailure = context.RecentFailure ?? "最近一次操作失败" + (code == "" ? "。" : "，错误码 " + code + "。") };
            }
            return await doctor.Run(context);
        }
        finally { operation.Release(); }
    }
    public async Task<DoctorFixReceipt> FixDoctor(DoctorFixRequest request)
    {
        if (request.Action is not ("close_processes" or "clean_cache" or "reset_config" or "repair_client" or "firewall_allow" or "firewall_undo"))
            throw new InvalidDataException("未知诊断修复操作。");
        if (!await operation.WaitAsync(0)) throw new InvalidOperationException("当前操作完成后再执行修复。");
        DoctorFixReceipt receipt;
        try {
            if (request.Action != "close_processes" && !request.Confirmed) throw new InvalidOperationException("请先确认修复操作。");
            var context = DoctorContext();
            switch (request.Action) {
                case "close_processes": receipt = await doctorFixer.Close(context, request); break;
                case "clean_cache": receipt = await Task.Run(() => DoctorFixer.Clean(context)); break;
                case "reset_config":
                    var reset = GameConfiguration.Reset(confirmed: true, Profile.ClientSpec);
                    receipt = new(request.Action, true, reset.Reset ? "DNF.cfg 已备份并重置。" : "未发现 DNF.cfg，无需重置。", DateTimeOffset.UtcNow.ToString("O")); break;
                case "repair_client":
                    EnsureValidClientDirectory(); RequireNoGames(); await CheckCore(); await InstallContent();
                    receipt = new(request.Action, true, "客户端已通过签名校验与修复。", DateTimeOffset.UtcNow.ToString("O")); break;
                case "firewall_allow": case "firewall_undo":
                    DoctorFixer.RequireClient(context.ClientDirectory, context.Profile.ClientSpec);
                    using (var limit = new CancellationTokenSource(TimeSpan.FromSeconds(2))) {
                        var current = await DoctorSystem.Firewall(context.ClientDirectory, limit.Token, context.Profile.ClientSpec);
                        if (request.Action == "firewall_allow") DoctorFirewall.RequireNoBlock(current);
                        var plan = new DoctorFirewallPlan(Guid.NewGuid().ToString("N"), request.Action == "firewall_allow" ? DoctorFirewallAction.EnsureDnfAllowRules : DoctorFirewallAction.UndoOwnedDnfRules,
                            DateTimeOffset.UtcNow.AddSeconds(60).ToString("O"), Path.GetFullPath(Path.Combine(context.ClientDirectory, context.Profile.ClientSpec.ExecutableName)), stateRoot, DoctorFirewall.Fingerprint(current));
                        receipt = await DoctorElevatedHelper.Start(plan);
                    }
                    break;
                default: throw new InvalidDataException("未知诊断修复操作。");
            }
        } catch (Exception error) {
            receipt = new(request.Action, false, DoctorText.Clean(FormatUserError(error)), DateTimeOffset.UtcNow.ToString("O"));
        } finally { download = null; operation.Release(); }
        // Confirmation tokens are ephemeral UI state, never retained/exported.
        doctor.AddReceipt(receipt with { ConfirmationId = null }); return receipt;
    }
    public async Task<DiagnosticExport> ExportDoctor(string target)
    {
        var report = doctor.Latest;
        if (report is null || report.Running) throw new InvalidOperationException("请先完成体检再导出。");
        var latest = diagnostics.Status.Clips.FirstOrDefault();
        return latest is null ? await Task.Run(() => DiagnosticStorage.ExportDoctorOnly(report, target)) : await diagnostics.Export(latest.SessionId, target, report);
    }
    public void StopProtectedGames()
    {
#if ANTICHEAT
        lock (guardLock) { guardClosing = true; guardLifetime.Cancel(); foreach (var session in protectedGames) session.Dispose(); protectedGames.Clear(); }
#endif
    }
    public static string FormatUserError(Exception error) => error switch
    {
        AccountApiException => error.Message,
        DownloadUnavailableException => error.Message,
        Win32Exception native => LaunchErrors.Win32(native.NativeErrorCode),
        UnauthorizedAccessException => LaunchErrors.Win32(5),
        HttpRequestException => "无法连接服务器或证书验证失败。请检查网络和后台配置。",
        FileNotFoundException or DirectoryNotFoundException => "找不到客户端核心文件或目录，可能是客户端路径选择错误，请点击「更改」选择包含完整游戏资源（如 ImagePacks2）的正确客户端目录。",
        IOException io when (io.HResult & 0xffff) is 32 or 33 => LaunchErrors.Win32(io.HResult & 0xffff),
        IOException io when (io.HResult & 0xffff) is 39 or 112 => LaunchErrors.Win32(112),
        IOException io when error is not InvalidDataException && io.HResult == unchecked((int)0x80131620) && HasChinese(io.Message) => io.Message,
        IOException when error is not InvalidDataException => "文件无法读写，请检查目录权限、剩余空间及游戏是否已退出。",
        InvalidDataException or InvalidOperationException when HasChinese(error.Message) => error.Message,
        InvalidDataException or InvalidOperationException => "游戏启动失败，可能是客户端路径选择错误或缺少核心文件，请点击「更改」选择包含完整游戏资源（如 ImagePacks2）的正确客户端目录。",
        OperationCanceledException => "操作已取消或超时。",
        _ => "操作未完成，请重试并联系管理员。"
    };
    private static bool HasChinese(string? text) => !string.IsNullOrEmpty(text) && text.Any(c => c is >= '\u4e00' and <= '\u9fff');
    internal static bool HasProcessExited(Process process)
    {
        try { return process.HasExited; }
        catch (Exception error) when (error is InvalidOperationException or Win32Exception or NotSupportedException or ObjectDisposedException) { return true; }
    }
    internal static SafeProcessHandle? TryOpenProcessForExitCode(Process process)
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            var handle = OpenProcess(0x1000 /* PROCESS_QUERY_LIMITED_INFORMATION */, false, process.Id);
            if (!handle.IsInvalid) return handle;
            handle.Dispose();
            return null;
        }
        catch (Exception error) when (error is InvalidOperationException or Win32Exception or ObjectDisposedException)
        {
            return null;
        }
    }
    internal static bool TryGetProcessExitCode(Process process, out uint exitCode, SafeProcessHandle? queryHandle = null)
    {
        exitCode = 0;
        try
        {
            if (OperatingSystem.IsWindows())
            {
                if (queryHandle is not null && !queryHandle.IsInvalid && GetExitCodeProcess(queryHandle, out var queried) && queried != 259)
                {
                    exitCode = queried;
                    return true;
                }
                if (GetExitCodeProcess(process.SafeHandle, out var code) && code != 259)
                {
                    exitCode = code;
                    return true;
                }
                return false;
            }
            exitCode = unchecked((uint)process.ExitCode);
            return true;
        }
        catch (Exception error) when (error is InvalidOperationException or Win32Exception or NotSupportedException or ObjectDisposedException)
        {
            return false;
        }
    }
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, int pid);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetExitCodeProcess(SafeProcessHandle process, out uint exitCode);
    public void Dispose() { StopProtectedGames(); download?.Cancel(); diagnostics.Dispose(); foreach (var (_, p) in games) p.Dispose(); operation.Dispose(); }
}
