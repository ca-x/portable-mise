using System.Diagnostics;
using System.Windows;
using System.Windows.Threading;
using PortableMise.Models;
using PortableMise.Localization;
using PortableMise.Services;

namespace PortableMise.ViewModels;

public sealed partial class MainViewModel
{
    private string? completionStatus;
    private string toolsDiskUsage = "—", cacheDiskUsage = "—", stateDiskUsage = "—";
    private bool hasHealthReport;
    private bool healthNeedsRepair;
    private readonly List<string> pendingLogLines = [];
    private DispatcherTimer? logFlushTimer;

    public Task InitializeAsync() => RunOperationAsync("检查工作区", RefreshCoreAsync);

    // ---------- FN-04: workspace disk usage ----------
    public string ToolsDiskUsage { get => toolsDiskUsage; private set => Set(ref toolsDiskUsage, value); }
    public string CacheDiskUsage { get => cacheDiskUsage; private set => Set(ref cacheDiskUsage, value); }
    public string StateDiskUsage { get => stateDiskUsage; private set => Set(ref stateDiskUsage, value); }

    private void ScheduleDiskUsage()
    {
        _ = Task.Run(async () =>
        {
            try
            {
                var paths = AppPaths.Resolve(Settings.Copy(), appDirectory);
                string tools = await ComputeDirectorySizeAsync(paths.ToolsRoot);
                string cache = await ComputeDirectorySizeAsync(paths.CacheDirectory);
                string state = await ComputeDirectorySizeAsync(paths.StateDirectory);
                Ui(() => { ToolsDiskUsage = tools; CacheDiskUsage = cache; StateDiskUsage = state; });
            }
            catch (Exception) { /* usage display is best effort */ }
        });
    }

    private static async Task<string> ComputeDirectorySizeAsync(string directory)
    {
        if (!Directory.Exists(directory)) return UiText.T("0 B");
        long total = 0;
        try
        {
            foreach (var file in Directory.EnumerateFiles(directory, "*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true }))
            {
                try { total += new FileInfo(file).Length; }
                catch (IOException) { }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        return FormatBytes(total);
    }

    private static string FormatBytes(long bytes) => bytes switch
    {
        >= 1_073_741_824 => UiText.F("{0:0.#} GB", bytes / 1073741824d),
        >= 1_048_576 => UiText.F("{0:0.#} MB", bytes / 1048576d),
        >= 1024 => UiText.F("{0:0} KB", bytes / 1024d),
        _ => UiText.F("{0} B", bytes),
    };

    // ---------- FN-03: environment health check ----------
    public IReadOnlyList<HealthItem> HealthItems { get; private set; } = [];
    public bool HasHealthReport { get => hasHealthReport; private set => Set(ref hasHealthReport, value); }
    public bool HealthNeedsRepair { get => healthNeedsRepair; private set => Set(ref healthNeedsRepair, value); }

    private async Task CheckEnvironmentAsync(AppSettings snapshot, CancellationToken cancellationToken)
    {
        var paths = AppPaths.Resolve(snapshot, appDirectory);
        var items = new List<HealthItem>();
        bool installed = File.Exists(paths.MiseExecutable) && File.Exists(paths.MiseShimExecutable);
        items.Add(new HealthItem(UiText.T("mise 可执行文件与 shim 成对存在"), installed, UiText.T("点击「安装 mise」重新部署二进制。"), false));
        bool configured = installed && terminal.IsConfigured(snapshot);
        items.Add(new HealthItem(UiText.T("终端环境已登记到当前用户"), configured, UiText.T("点击「恢复环境」重新登记 PATH 与 shims。"), true));
        bool configOk;
        try { var listing = await mise.RunAsync(snapshot, ["config", "ls"], cancellationToken: cancellationToken); configOk = listing.ExitCode == 0; }
        catch (OperationCanceledException) { throw; }
        catch (Exception) { configOk = false; }
        items.Add(new HealthItem(UiText.T("全局配置文件可解析"), configOk, UiText.T("在「工具配置与维护」中检查 config.toml。"), false));
        if (snapshot.ProxyMode == ProxyMode.Custom)
        {
            bool proxyOk;
            try { await installer.TestProxyAsync(snapshot, cancellationToken); proxyOk = true; }
            catch (OperationCanceledException) { throw; }
            catch (Exception error) { Log(UiText.F("代理测试失败：{0}", error.Message)); proxyOk = false; }
            items.Add(new HealthItem(UiText.T("自定义代理可达"), proxyOk, UiText.T("在「设置 · 代理」中检查地址，或改用系统代理。"), false));
        }
        if (installed)
        {
            try { await mise.RunAsync(snapshot, ["doctor"], Log, cancellationToken); }
            catch (OperationCanceledException) { throw; }
            catch (Exception error) { Log(error.Message); }
        }
        Ui(() =>
        {
            HealthItems = items;
            HealthNeedsRepair = items.Any(item => item.CanRepair && !item.Passed);
            HasHealthReport = true;
        });
    }

    private async Task RunOperationAsync(string title, Func<AppSettings, CancellationToken, Task> action)
    {
        if (!await gate.WaitAsync(0)) return;
        operation = new CancellationTokenSource();
        IsBusy = true;
        completionStatus = null;
        title = UiText.T(title);
        StatusText = title;
        StatusDetail = UiText.T("正在处理，可在终端页查看实时记录。");
        Log("── " + title + " ──");
        var clock = Stopwatch.StartNew();
        try
        {
            var snapshot = Settings.Copy();
            AppPaths.Resolve(snapshot, appDirectory);
            ProxySupport.Validate(snapshot);
            NotifyPaths();
            await action(snapshot, operation.Token);
            string elapsed = clock.Elapsed.TotalSeconds >= 1 ? UiText.F("，用时 {0:0} 秒", clock.Elapsed.TotalSeconds) : "";
            StatusText = completionStatus ?? UiText.F("{0}完成{1}。", title, elapsed);
            StatusDetail = UiText.F("{0}已完成。", title);
        }
        catch (OperationCanceledException) { StatusText = UiText.T("已取消"); StatusDetail = UiText.T("本次操作已停止。"); Log(UiText.T("操作已取消。")); }
        catch (Exception error) { ReportError(error); }
        finally
        {
            LastOperation = DateTimeOffset.Now.ToString("HH:mm") + " · " + title;
            IsBusy = false;
            completionStatus = null;
            operation.Dispose(); operation = null; gate.Release();
        }
    }

    /// <summary>Batches log lines so a chatty child process does not rebuild the whole text box per line.</summary>
    private void Log(string text) => Ui(() =>
    {
        pendingLogLines.Add(DateTimeOffset.Now.ToString("HH:mm:ss") + "  " + ProxySupport.Sanitize(text));
        if (logFlushTimer != null) return;
        logFlushTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
        logFlushTimer.Tick += (_, _) => FlushLog();
        logFlushTimer.Start();
    });

    private void FlushLog()
    {
        if (pendingLogLines.Count == 0) return;
        var chunk = string.Concat(pendingLogLines.Select(line => line + Environment.NewLine));
        pendingLogLines.Clear();
        string updated = LogText + chunk;
        if (updated.Length > 250_000)
        {
            int cut = updated.IndexOf('\n', updated.Length - 200_000);
            updated = cut < 0 ? updated[^200_000..] : updated[(cut + 1)..];
        }
        LogText = updated;
    }

    /// <summary>Builds a compact completion summary, e.g. "node@22、python@3.13 等 6 项".</summary>
    private static string SummarizeSpecs(IEnumerable<string> specifications)
    {
        var items = specifications.Where(item => !string.IsNullOrWhiteSpace(item)).Select(item => item.Trim()).ToList();
        if (items.Count == 0) return UiText.T("0 项");
        const int previewLimit = 4;
        if (items.Count <= previewLimit) return string.Join(UiText.T("、"), items);
        return UiText.F("{0} 等 {1} 项", string.Join(UiText.T("、"), items.Take(previewLimit)), items.Count);
    }

    private async Task CommitSettingsAsync(AppSettings snapshot, CancellationToken ct)
    {
        var paths = AppPaths.Resolve(snapshot, appDirectory);
        snapshot.MiseDirectory = AppPaths.PortablePath(paths.MiseRoot, appDirectory);
        snapshot.ToolsDirectory = AppPaths.PortablePath(paths.ToolsRoot, appDirectory);
        if (snapshot.UpdateIntervalHours < 1 || snapshot.UpdateIntervalHours > 168)
            throw new InvalidOperationException(UiText.T("自动更新间隔请设置为 1 到 168 小时。"));
        await settingsGate.WaitAsync(ct);
        try
        {
            snapshot.AskBeforeClosing = Settings.AskBeforeClosing;
            snapshot.CloseToTray = Settings.CloseToTray;
            await store.SaveAsync(snapshot, ct);
            Settings = snapshot;
            Notify(nameof(CloseBehaviorChoice));
        }
        finally { settingsGate.Release(); }
    }

    public async Task RememberCloseChoiceAsync(bool closeToTray)
    {
        await settingsGate.WaitAsync();
        try
        {
            var snapshot = Settings.Copy();
            snapshot.CloseToTray = closeToTray;
            snapshot.AskBeforeClosing = false;
            await store.SaveAsync(snapshot);
            Settings = snapshot;
            Notify(nameof(CloseBehaviorChoice));
        }
        finally { settingsGate.Release(); }
    }

    private async Task RefreshCoreAsync(AppSettings snapshot, CancellationToken ct)
    {
        var paths = AppPaths.Resolve(snapshot, appDirectory);
        IsInstalled = File.Exists(paths.MiseExecutable) && File.Exists(paths.MiseShimExecutable);
        string versionOutput = IsInstalled ? await mise.GetVersionAsync(snapshot, ct) : "";
        MiseVersion = IsInstalled ? versionOutput.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? versionOutput
            : UiText.T("未安装");
        var tools = IsInstalled ? await mise.GetToolsAsync(snapshot, ct) : [];
        MergeTools(tools);
        Notify(nameof(ToolCount)); NotifyPaths();
        bool configured = IsInstalled && terminal.IsConfigured(snapshot);
        IsTerminalConfigured = configured;
        Log(IsInstalled ? UiText.F("mise {0}，发现 {1} 个工具版本。", MiseVersion, Tools.Count) : UiText.T("尚未安装 mise，点击一键安装开始。"));
        if (IsInstalled && !configured) Log(UiText.T("当前终端环境尚未登记或目录已移动；点击一键恢复即可重新登记。"));
        ScheduleDiskUsage();
    }

    private async Task CheckApplicationUpdateAsync(AppSettings snapshot, CancellationToken ct)
    {
        availableRelease = await updater.CheckAsync(snapshot, ct);
        HasAppUpdate = availableRelease != null;
        AppUpdateText = availableRelease == null ? UiText.T("暂无可用的新版本，或仓库尚未发布桌面程序。") : UiText.F("可更新到 {0}", availableRelease.Version);
        Log(AppUpdateText);
        snapshot.LastApplicationCheckUtc = DateTimeOffset.UtcNow;
        await CommitSettingsAsync(snapshot, ct);
    }

    private async Task StageApplicationUpdateAsync(AppSettings snapshot, CancellationToken ct)
    {
        if (availableRelease == null) await CheckApplicationUpdateAsync(snapshot, ct);
        if (availableRelease == null) return;
        var staged = await updater.StageAsync(availableRelease, snapshot, Log, ct);
        Log(UiText.T("新版本校验通过，正在准备重启更新。"));
        ApplicationUpdateReady?.Invoke(staged);
    }

    public async Task CheckAutomaticUpdatesAsync()
    {
        if (IsBusy || NeedsRestore || toolEditorOpen) return;
        var now = DateTimeOffset.UtcNow;
        if (lastAutomaticAttempt != null && now - lastAutomaticAttempt < TimeSpan.FromMinutes(15)) return;
        bool Due(DateTimeOffset? last) => last == null || now - last >= TimeSpan.FromHours(Math.Clamp(Settings.UpdateIntervalHours, 1, 168));
        bool updateMise = Settings.AutoUpdateMise && IsInstalled && Due(Settings.LastMiseUpdateUtc);
        bool updateTools = Settings.AutoUpdateTools && IsInstalled && Due(Settings.LastToolsUpdateUtc);
        bool updateApplication = Settings.AutoUpdateApplication && Due(Settings.LastApplicationCheckUtc);
        if (!updateMise && !updateTools && !updateApplication) return;
        lastAutomaticAttempt = now;
        await RunOperationAsync("后台自动更新", async (s, ct) => {
            if (updateMise) { await mise.SelfUpdateAsync(s, Log, ct); s.LastMiseUpdateUtc = now; }
            if (updateTools) { await mise.UpgradeToolsAsync(s, Log, ct); s.LastToolsUpdateUtc = now; }
            await CommitSettingsAsync(s, ct);
            if (updateMise || updateTools) { await RefreshCoreAsync(s, ct); await PruneAfterUpgradeAsync(s, ct); }
            if (updateApplication) { await CheckApplicationUpdateAsync(s, ct); if (HasAppUpdate) await StageApplicationUpdateAsync(s, ct); }
        });
    }

    private static void Ui(Action action)
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher?.HasShutdownStarted == true) return;
        if (dispatcher == null || dispatcher.CheckAccess()) action(); else dispatcher.BeginInvoke(action);
    }
    private void ReportError(Exception error) => Ui(() => {
        StatusText = UiText.T("操作未完成");
        StatusDetail = ProxySupport.Sanitize(error.Message);
        Log(UiText.F("错误：{0}", error.Message));
    });
}
