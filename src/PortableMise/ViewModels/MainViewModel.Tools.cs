using System.Collections.ObjectModel;
using System.Windows.Threading;
using System.Windows;
using System.Windows.Input;
using PortableMise.Localization;
using PortableMise.Models;
using PortableMise.Services;

namespace PortableMise.ViewModels;

public enum QueueItemState { Pending, Running, Succeeded, Failed }

public sealed class QueuedTool : ObservableObject
{
    private QueueItemState state = QueueItemState.Pending;
    private string errorSummary = "";
    public QueuedTool(ToolInstallRequest request) { Request = request; }
    public ToolInstallRequest Request { get; }
    public string Label => Request.Options is { Count: > 0 } ? Request.Specification + "  ·  " + Request.Options.Count : Request.Specification;
    public QueueItemState State { get => state; private set => Set(ref state, value); }
    public string ErrorSummary { get => errorSummary; private set => Set(ref errorSummary, value); }
    public bool IsFailed => State == QueueItemState.Failed;

    public void MarkRunning() { ErrorSummary = ""; State = QueueItemState.Running; }
    public void MarkSucceeded() { ErrorSummary = ""; State = QueueItemState.Succeeded; }
    public void MarkFailed(string summary) { ErrorSummary = summary; State = QueueItemState.Failed; Notify(nameof(IsFailed)); }
    public void ResetToPending() { ErrorSummary = ""; State = QueueItemState.Pending; Notify(nameof(IsFailed)); }
}

public sealed partial class MainViewModel
{
    private readonly CoreToolDefinition languagePrompt = new("", UiText.T("添加语言"), "", []);
    private RegistryCache registryCache = null!;
    private CancellationTokenSource? completionCts;
    private readonly Dictionary<string, string[]> versionCache = new(StringComparer.OrdinalIgnoreCase);
    private DispatcherTimer? completionDebounce;
    private bool installingTools, toolEditorOpen;
    private string toolInstallStatus = UiText.T("等待安装");
    private string toolInstallLine = "";
    private bool specCompletionOpen;
    private int completionIndex;
    private string specError = "";

    public sealed record CompletionItem(string Title, string Subtitle, string Insert);

    public ObservableCollection<QueuedTool> QueuedTools { get; } = [];
    public bool HasQueuedTools => QueuedTools.Count > 0;
    public IReadOnlyList<CoreToolDefinition> CoreLanguageChoices { get; private set; } = [];
    public CoreToolDefinition SelectedLanguage
    {
        get => languagePrompt;
        set
        {
            if (value == null || value.Id.Length == 0) return;
            TryAction(() => AddToQueue(value.Id));
            System.Windows.Application.Current.Dispatcher.BeginInvoke(() => Notify(nameof(SelectedLanguage)));
        }
    }
    public ICommand QueueToolsCommand { get; private set; } = null!;
    public ICommand RetryFailedToolsCommand { get; private set; } = null!;
    public ICommand SmartEnterCommand { get; private set; } = null!;
    public ICommand CloseCompletionCommand { get; private set; } = null!;
    public ICommand EnqueueQuickToolCommand { get; private set; } = null!;
    public ICommand UninstallToolCommand { get; private set; } = null!;
    public ICommand UseToolVersionCommand { get; private set; } = null!;
    public ICommand OpenToolFolderCommand { get; private set; } = null!;
    public ICommand CopyToolSpecCommand { get; private set; } = null!;
    public ICommand UpgradeToolsPreviewCommand { get; private set; } = null!;
    public ICommand RollbackUpgradeCommand { get; private set; } = null!;
    public bool HasFailedQueuedTools => QueuedTools.Any(item => item.State == QueueItemState.Failed);
    public ICommand EditQueuedToolCommand { get; private set; } = null!;
    public ICommand RemoveQueuedToolCommand { get; private set; } = null!;
    public ICommand ExportToolsCommand { get; private set; } = null!;
    public ICommand ToolMaintenanceCommand { get; private set; } = null!;
    public ICommand LanguageMirrorsCommand { get; private set; } = null!;
    public bool IsInstallingTools { get => installingTools; private set => Set(ref installingTools, value); }
    public string ToolInstallStatus { get => toolInstallStatus; private set => Set(ref toolInstallStatus, value); }
    public string ToolInstallLine { get => toolInstallLine; private set => Set(ref toolInstallLine, value); }
    public ObservableCollection<CompletionItem> SpecCompletions { get; } = [];
    public bool IsSpecCompletionOpen { get => specCompletionOpen; set => Set(ref specCompletionOpen, value); }
    public int CompletionIndex { get => completionIndex; set => Set(ref completionIndex, Math.Clamp(value, 0, Math.Max(SpecCompletions.Count - 1, 0))); }
    public string SpecError { get => specError; private set => Set(ref specError, value); }
    public IReadOnlyList<CoreToolDefinition> QuickToolChoices { get; private set; } = [];

    private void InitializeToolCommands()
    {
        CoreLanguageChoices = [languagePrompt, .. CoreToolCatalog.Languages];
        string[] quick = ["node", "python", "go", "rust", "java", "bun"];
        QuickToolChoices = CoreToolCatalog.Languages.Where(language => quick.Contains(language.Id)).ToList();
        registryCache = new RegistryCache(appDirectory);
        QueueToolsCommand = new RelayCommand(QueueFromEditor, () => !string.IsNullOrWhiteSpace(ToolSpecification));
        RetryFailedToolsCommand = new AsyncCommand(
            () => RunOperationAsync("安装开发工具", InstallQueuedToolsAsync), ReportError,
            () => CanOperate && IsInstalled && QueuedTools.Any(item => item.State == QueueItemState.Failed));
        SmartEnterCommand = new RelayCommand(() => { if (!CommitCompletion()) QueueFromEditor(); });
        CloseCompletionCommand = new RelayCommand(CloseCompletion);
        EnqueueQuickToolCommand = new QueueItemStringCommand(spec => TryAction(() => AddToQueue(spec)));
        UninstallToolCommand = new ToolRowCommand(tool => RunOperationAsync("卸载工具版本", async (s, ct) =>
        {
            var result = await mise.RunAsync(s, ["uninstall", tool.Name + "@" + tool.Version], Log, ct);
            result.EnsureSuccess();
            await RefreshCoreAsync(s, ct);
            completionStatus = UiText.F("已卸载 {0}。", tool.Name + "@" + tool.Version);
        }), () => CanOperate);
        UseToolVersionCommand = new ToolRowCommand(tool => RunOperationAsync("设为全局默认", async (s, ct) =>
        {
            var result = await mise.RunAsync(s, ["use", "--global", "--yes", tool.Name + "@" + tool.Version], Log, ct);
            result.EnsureSuccess();
            await RefreshCoreAsync(s, ct);
            completionStatus = UiText.F("{0} 已设为全局默认。", tool.Name + "@" + tool.Version);
        }), () => CanOperate);
        OpenToolFolderCommand = new ToolRowCommand(tool =>
        {
            TryAction(() =>
            {
                var paths = AppPaths.Resolve(Settings.Copy(), appDirectory);
                string folder = Path.Combine(paths.ToolsRoot, "installs", tool.Name, tool.Version);
                if (!Directory.Exists(folder)) throw new InvalidOperationException(UiText.F("未找到安装目录：{0}", folder));
                OpenLocation(folder);
            });
            return Task.CompletedTask;
        }, () => true);
        CopyToolSpecCommand = new ToolRowCommand(tool =>
        {
            TryAction(() => System.Windows.Clipboard.SetText(tool.Name + "@" + tool.Version));
            return Task.CompletedTask;
        }, () => true);
        UpgradeToolsPreviewCommand = Action("升级工具", PreviewUpgradeAsync);
        RollbackUpgradeCommand = Action("回滚上次升级", RollbackLastUpgradeAsync);
        EditQueuedToolCommand = new QueueItemCommand(tool => TryAction(() => EditQueuedTool(tool)));
        RemoveQueuedToolCommand = new QueueItemCommand(tool => QueuedTools.Remove(tool));
        InstallToolCommand = new AsyncCommand(
            () => RunOperationAsync("安装开发工具", InstallQueuedToolsAsync), ReportError,
            () => CanOperate && IsInstalled && (QueuedTools.Count > 0 || !string.IsNullOrWhiteSpace(ToolSpecification)));
        ExportToolsCommand = new AsyncCommand(() => RunOperationAsync("导出工具", ExportToolsAsync), ReportError,
            () => CanOperate && IsInstalled);
        LanguageMirrorsCommand = Action("语言镜像", OpenLanguageMirrorsAsync);
        ToolMaintenanceCommand = Action("工具配置与维护", async (settings, cancellationToken) =>
        {
            var window = new ToolMaintenanceDialog(AppPaths.Resolve(settings, appDirectory), settings, mise, PersistSettingsAsync)
            {
                Owner = System.Windows.Application.Current.MainWindow
            };
            window.ShowDialog();
            if (window.AppliedChanges)
                await RefreshCoreAsync(settings, cancellationToken);
        });
        QueuedTools.CollectionChanged += (_, _) =>
        {
            Notify(nameof(HasQueuedTools));
            Notify(nameof(HasFailedQueuedTools));
            CommandManager.InvalidateRequerySuggested();
        };
    }

    private Task OpenLanguageMirrorsAsync(AppSettings snapshot, CancellationToken cancellationToken)
    {
        var window = new LanguageMirrorsDialog(AppPaths.Resolve(snapshot, appDirectory), snapshot, mise)
        {
            Owner = System.Windows.Application.Current.MainWindow
        };
        using var cancel = cancellationToken.Register(() => window.Dispatcher.BeginInvoke(() =>
        {
            if (window.IsVisible) window.Close();
        }));
        window.ShowDialog();
        cancellationToken.ThrowIfCancellationRequested();
        return Task.CompletedTask;
    }

    private void QueueFromEditor()
    {
        try { QueueToolInput(); }
        catch (InvalidOperationException error)
        {
            if (!IsInstallingTools)
            {
                ToolInstallStatus = UiText.T("请检查输入");
                ToolInstallLine = error.Message;
            }
            ReportError(error);
        }
    }

    private void QueueToolInput()
    {
        AddToQueue(ToolSpecification);
        ToolSpecification = "";
    }

    private void EditQueuedTool(QueuedTool tool)
    {
        int index = QueuedTools.IndexOf(tool);
        if (index < 0) return;
        var snapshot = Settings.Copy();
        var editable = tool.Request;
        var definition = CoreToolCatalog.Find(ToolSpecifications.ToolName(editable.Specification));
        var window = new ToolOptionsDialog(editable.Specification, editable.Options ?? new Dictionary<string, string>(), definition,
            AppPaths.Resolve(snapshot, appDirectory), snapshot, mise, CanOperate)
        {
            Owner = System.Windows.Application.Current.MainWindow
        };
        toolEditorOpen = true;
        try { if (window.ShowDialog() != true) return; }
        finally { toolEditorOpen = false; }
        var replacement = new ToolInstallRequest(window.Specification, new Dictionary<string, string>(window.Options, StringComparer.Ordinal));
        ToolSpecifications.InstallArguments([replacement]);
        bool needsCompanion = definition?.Id == "rust"
            && replacement.Options?.GetValueOrDefault("mr_boxington") == "true"
            && !QueuedTools.Any(item => ToolSpecifications.ToolName(item.Request.Specification) == "mr-boxington");
        if (needsCompanion && QueuedTools.Count == ToolSpecifications.QueueLimit)
            throw new InvalidOperationException(UiText.T("请先腾出一个队列位置，以便加入 mr-boxington。"));
        index = QueuedTools.IndexOf(tool);
        // The batch can finish while the editor is open. An edited request is a new pending item.
        if (index < 0)
        {
            if (QueuedTools.Count + (needsCompanion ? 2 : 1) > ToolSpecifications.QueueLimit)
                throw new InvalidOperationException(UiText.T("队列已满。"));
            QueuedTools.Add(Track(new QueuedTool(replacement)));
        }
        else
            QueuedTools[index] = Track(new QueuedTool(replacement));
        if (needsCompanion) QueuedTools.Add(Track(new QueuedTool(new ToolInstallRequest("mr-boxington"))));
    }

    private QueuedTool Track(QueuedTool tool)
    {
        tool.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(QueuedTool.IsFailed)) Notify(nameof(HasFailedQueuedTools));
        };
        return tool;
    }

    private void AddToQueue(string input)
    {
        var plain = QueuedTools.Where(item => item.Request.Options is not { Count: > 0 }).Select(item => item.Request.Specification)
            .ToHashSet(StringComparer.Ordinal);
        var additions = ToolSpecifications.Parse(input).Where(plain.Add).Select(ToolSpecifications.ToEditable).ToArray();
        if (QueuedTools.Count + additions.Length > ToolSpecifications.QueueLimit)
            throw new InvalidOperationException(UiText.F("队列最多容纳 {0} 个工具。", ToolSpecifications.QueueLimit));
        foreach (var request in additions)
            QueuedTools.Add(Track(new QueuedTool(request)));
    }

    private async Task InstallQueuedToolsAsync(AppSettings settings, CancellationToken cancellationToken)
    {
        try { QueueToolInput(); }
        catch (InvalidOperationException error)
        {
            ToolInstallStatus = UiText.T("请检查输入");
            ToolInstallLine = error.Message;
            throw;
        }
        var batch = QueuedTools.Where(tool => tool.State is QueueItemState.Pending or QueueItemState.Failed).ToArray();
        if (batch.Length == 0) return;
        IsInstallingTools = true;
        ToolInstallLine = "";
        var succeeded = new List<QueuedTool>();
        var failed = new List<QueuedTool>();
        try
        {
            for (int index = 0; index < batch.Length; index++)
            {
                var tool = batch[index];
                cancellationToken.ThrowIfCancellationRequested();
                tool.MarkRunning();
                ToolInstallStatus = UiText.F("正在安装 {0}/{1} · {2}", index + 1, batch.Length, tool.Request.Specification);
                var recentOutput = new List<string>();
                void Capture(string line)
                {
                    LogToolInstall(line);
                    string output = ProxySupport.Sanitize(line).Trim();
                    if (output.Length == 0) return;
                    ToolInstallLine = output;
                    recentOutput.Add(output);
                    if (recentOutput.Count > 3) recentOutput.RemoveAt(0);
                }
                try
                {
                    Log("── " + tool.Request.Specification + " ──");
                    await mise.InstallToolsAsync(settings, [tool.Request], Capture, cancellationToken);
                    tool.MarkSucceeded();
                    succeeded.Add(tool);
                }
                catch (OperationCanceledException)
                {
                    tool.MarkFailed(UiText.T("已取消，可重试"));
                    failed.Add(tool);
                    ToolInstallStatus = UiText.T("安装已取消");
                    throw;
                }
                catch (Exception error)
                {
                    var summary = string.Join("  ", recentOutput.TakeLast(2).Append(ProxySupport.Sanitize(error.Message)).Distinct());
                    tool.MarkFailed(summary);
                    failed.Add(tool);
                    Log(UiText.F("{0} 安装失败：{1}", tool.Request.Specification, error.Message));
                    if (settings.StopOnInstallFailure)
                    {
                        ToolInstallStatus = UiText.F("{0} 失败 · 后续已跳过", tool.Request.Specification);
                        throw;
                    }
                }
            }
            foreach (var tool in succeeded)
                QueuedTools.Remove(tool);
            completionStatus = failed.Count == 0
                ? UiText.F("已安装 {0}。", SummarizeSpecs(succeeded.Select(tool => tool.Request.Specification)))
                : UiText.F("已安装 {0}；{1} 项未完成，可重试。", SummarizeSpecs(succeeded.Select(tool => tool.Request.Specification)), failed.Count);
            ToolInstallStatus = failed.Count == 0 ? completionStatus : UiText.F("成功 {0} 项 · 失败 {1} 项", succeeded.Count, failed.Count);
            await RefreshCoreAsync(settings, cancellationToken);
        }
        finally { IsInstallingTools = false; }
    }

    private void LogToolInstall(string line) => Ui(() =>
    {
        Log(line);
        string output = ProxySupport.Sanitize(line).Trim();
        if (output.Length > 0)
            ToolInstallLine = output;
    });

    /// <summary>Persists preference edits made inside dialogs (e.g. the maintenance auto-prune switch).</summary>
    public async Task PersistSettingsAsync(AppSettings configured)
    {
        configured.FirstRunCompleted = Settings.FirstRunCompleted;
        await CommitSettingsAsync(configured, CancellationToken.None);
    }

    // ---------- Automatic historical-version cleanup (runs after upgrades when enabled) ----------

    private async Task PruneAfterUpgradeAsync(AppSettings snapshot, CancellationToken cancellationToken)
    {
        if (!Settings.AutoPruneVersions) return;
        if (Settings.AutoPruneStrategy == "newest")
            await PruneKeepNewestAsync(snapshot, Math.Clamp(Settings.AutoPruneKeepCount, 1, 10), cancellationToken);
        else
            await PruneUnusedAsync(snapshot, cancellationToken);
        await RefreshCoreAsync(snapshot, cancellationToken);
    }

    private async Task PruneUnusedAsync(AppSettings snapshot, CancellationToken cancellationToken)
    {
        Log(UiText.T("正在自动清理未使用的历史版本…"));
        var result = await mise.RunAsync(snapshot, ["prune", "--tools", "--yes"], Log, cancellationToken);
        result.EnsureSuccess();
        Log(UiText.T("历史版本清理完成。"));
    }

    private async Task PruneKeepNewestAsync(AppSettings snapshot, int keepCount, CancellationToken cancellationToken)
    {
        var tools = await mise.GetToolsAsync(snapshot, cancellationToken);
        var targets = VersionsToPrune(tools, keepCount);
        if (targets.Count == 0)
        {
            Log(UiText.T("没有需要清理的历史版本。"));
            return;
        }
        Log(UiText.F("自动清理 {0} 个历史版本：{1}", targets.Count, string.Join(UiText.T("、"), targets)));
        foreach (var chunk in targets.Chunk(8))
        {
            var result = await mise.RunAsync(snapshot, ["uninstall", .. chunk], Log, cancellationToken);
            result.EnsureSuccess();
        }
        Log(UiText.T("历史版本清理完成。"));
    }

    internal static IReadOnlyList<string> VersionsToPruneForTests(IReadOnlyList<ToolInfo> tools, int keepCount) => VersionsToPrune(tools, keepCount);

    /// <summary>Pure planner: pick tool@version rows to remove so each tool keeps its newest `keepCount` installed
    /// versions plus the active one and every version matching the declared request. Unparseable versions are kept.</summary>
    internal static IReadOnlyList<string> VersionsToPrune(IReadOnlyList<ToolInfo> tools, int keepCount)
    {
        var targets = new List<string>();
        foreach (var group in tools.Where(tool => tool.Installed).GroupBy(tool => tool.Name, StringComparer.OrdinalIgnoreCase))
        {
            var ordered = group.OrderByDescending(tool => ParseVersionKey(tool.Version)).ToList();
            var requested = group.Where(tool => !string.IsNullOrWhiteSpace(tool.Requested)).Select(tool => tool.Requested.Trim()).ToList();
            var keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var row in ordered.Take(keepCount)) keep.Add(row.Version);
            foreach (var row in group.Where(tool => tool.Active)) keep.Add(row.Version);
            foreach (var row in group.Where(tool => MatchesRequested(tool, requested))) keep.Add(row.Version);
            targets.AddRange(ordered.Where(tool => tool.Installed && !keep.Contains(tool.Version)).Select(tool => tool.Name + "@" + tool.Version));
        }
        return targets;
    }

    private static bool MatchesRequested(ToolInfo tool, List<string> requested) =>
        requested.Any(request => tool.Version == request
            || tool.Version.StartsWith(request + ".", StringComparison.Ordinal)
            || tool.Version.StartsWith(request + "-", StringComparison.Ordinal));

    private static (bool Ok, Version Value) ParseVersionKey(string version)
    {
        string core = version.Split(['+', '-'])[0];
        if (System.Version.TryParse(core, out var parsed)) return (true, parsed);
        return (false, new Version(0, 0));
    }

    // ---------- Upgrade preview, snapshot and rollback (FN-01) ----------

    private async Task PreviewUpgradeAsync(AppSettings snapshot, CancellationToken cancellationToken)
    {
        var outdated = await mise.GetOutdatedAsync(snapshot, cancellationToken);
        if (outdated.Count == 0)
        {
            completionStatus = UiText.T("所有工具均已是最新版本。");
            Log(completionStatus);
            return;
        }
        var dialog = new ToolUpgradeDialog(outdated) { Owner = System.Windows.Application.Current.MainWindow };
        if (dialog.ShowDialog() != true) return;
        var selected = dialog.SelectedTools;
        if (selected.Count == 0) { completionStatus = UiText.T("未选择要升级的工具。"); return; }
        await SnapshotUpgradeAsync(snapshot, cancellationToken);
        await mise.UpgradeToolsAsync(snapshot, selected, Log, cancellationToken);
        snapshot.LastToolsUpdateUtc = DateTimeOffset.UtcNow;
        await CommitSettingsAsync(snapshot, cancellationToken);
        await RefreshCoreAsync(snapshot, cancellationToken);
        await PruneAfterUpgradeAsync(snapshot, cancellationToken);
        NotifyUpgradeSnapshots();
        completionStatus = UiText.F("已升级 {0}。", SummarizeSpecs(selected));
    }

    private async Task SnapshotUpgradeAsync(AppSettings snapshot, CancellationToken cancellationToken)
    {
        var paths = AppPaths.Resolve(snapshot, appDirectory);
        var directory = Path.Combine(paths.StateDirectory, "upgrade-snapshots", DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss"));
        Directory.CreateDirectory(directory);
        var listing = await mise.RunAsync(snapshot, ["ls", "--installed", "--json"], cancellationToken: cancellationToken);
        await File.WriteAllTextAsync(Path.Combine(directory, "tools.json"), listing.StandardOutput, cancellationToken);
        string configPath = Path.Combine(paths.ConfigDirectory, "config.toml");
        if (File.Exists(configPath))
            File.Copy(configPath, Path.Combine(directory, "config.toml"));
        PruneSnapshots(directory);
    }

    private void PruneSnapshots(string latest)
    {
        try
        {
            var root = Path.GetDirectoryName(latest);
            if (root == null) return;
            var all = Directory.GetDirectories(root).OrderByDescending(name => name, StringComparer.Ordinal).ToList();
            foreach (var stale in all.Skip(5)) Directory.Delete(stale, recursive: true);
        }
        catch (IOException) { }
    }

    private async Task RollbackLastUpgradeAsync(AppSettings snapshot, CancellationToken cancellationToken)
    {
        var paths = AppPaths.Resolve(snapshot, appDirectory);
        var root = Path.Combine(paths.StateDirectory, "upgrade-snapshots");
        var latest = Directory.Exists(root) ? Directory.GetDirectories(root).OrderByDescending(name => name, StringComparer.Ordinal).FirstOrDefault() : null;
        string configSnapshot = latest == null ? "" : Path.Combine(latest, "config.toml");
        if (latest == null || !File.Exists(configSnapshot))
            throw new InvalidOperationException(UiText.T("没有可用的升级快照，无法回滚。"));
        string configPath = Path.Combine(paths.ConfigDirectory, "config.toml");
        string backup = configPath + ".pre-rollback";
        if (File.Exists(configPath)) File.Copy(configPath, backup, overwrite: true);
        File.Copy(configSnapshot, configPath, overwrite: true);
        Log(UiText.T("已恢复升级前的全局工具配置，正在重新生成 shims。"));
        var reshim = await mise.RunAsync(snapshot, ["reshim"], Log, cancellationToken);
        reshim.EnsureSuccess();
        await RefreshCoreAsync(snapshot, cancellationToken);
        NotifyUpgradeSnapshots();
        completionStatus = UiText.T("已回滚到上次升级前的工具配置。");
    }

    internal void NotifyUpgradeSnapshots() => Notify(nameof(HasUpgradeSnapshots));

    // ---------- Specification completion (UX-02) ----------

    private void ScheduleCompletionUpdate()
    {
        if (completionDebounce == null)
        {
            completionDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
            completionDebounce.Tick += async (_, _) => { completionDebounce.Stop(); await UpdateCompletionAsync(); };
        }
        completionDebounce.Stop();
        completionDebounce.Start();
    }

    private void CloseCompletion() { IsSpecCompletionOpen = false; SpecCompletions.Clear(); }

    private async Task UpdateCompletionAsync()
    {
        completionCts?.Cancel();
        var cts = new CancellationTokenSource();
        completionCts = cts;
        try
        {
            string input = ToolSpecification;
            // Live validation: surface invalid specs while typing instead of only on Enter.
            if (string.IsNullOrWhiteSpace(input)) SpecError = "";
            else
            {
                try { ToolSpecifications.Parse(input); SpecError = ""; }
                catch (InvalidOperationException error) { SpecError = ProxySupport.Sanitize(error.Message); }
            }
            Notify(nameof(SpecError));

            string token = input.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? "";
            if (token.Length == 0) { CloseCompletion(); return; }
            var candidates = new List<CompletionItem>();
            int atIndex = token.IndexOf('@');
            if (atIndex < 0)
            {
                var registry = await registryCache.GetAsync(Settings.Copy(), mise, cts.Token).ConfigureAwait(true);
                candidates = registry.Where(entry => entry.Matches(token)).Take(8)
                    .Select(entry => new CompletionItem(entry.Name, entry.Description, ReplaceLastToken(input, entry.Name))).ToList();
            }
            else
            {
                string name = token[..atIndex];
                string query = token[(atIndex + 1)..];
                if (name.Length == 0) { CloseCompletion(); return; }
                var versions = await GetRemoteVersionsAsync(name, cts.Token).ConfigureAwait(true);
                var matches = versions.Where(version => version.StartsWith(query, StringComparison.OrdinalIgnoreCase)).Take(8).ToList();
                if (matches.Count == 0 && query.Length == 0)
                    matches = versions.Take(5).ToList();
                candidates = matches.Select(version => new CompletionItem(version, name + "@" + version, ReplaceLastToken(input, name + "@" + version))).ToList();
            }
            SpecCompletions.Clear();
            foreach (var item in candidates) SpecCompletions.Add(item);
            CompletionIndex = 0;
            IsSpecCompletionOpen = candidates.Count > 0;
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { Log(UiText.F("补全不可用：{0}", error.Message)); CloseCompletion(); }
    }

    private async Task<string[]> GetRemoteVersionsAsync(string name, CancellationToken cancellationToken)
    {
        if (versionCache.TryGetValue(name, out var cached)) return cached;
        try
        {
            var result = await mise.RunAsync(Settings.Copy(), ["ls-remote", name], cancellationToken: cancellationToken).ConfigureAwait(true);
            result.EnsureSuccess();
            var versions = result.StandardOutput.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).Select(line => line.Trim())
                .Where(line => line.Length > 0 && !line.Contains(' ')).ToArray();
            Array.Reverse(versions);
            versionCache[name] = versions;
            return versions;
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            Log(UiText.F("无法获取 {0} 的版本列表：{1}", name, error.Message));
            versionCache[name] = [];
            return [];
        }
    }

    private static string ReplaceLastToken(string input, string insertion)
    {
        int start = input.Length;
        while (start > 0 && !char.IsWhiteSpace(input[start - 1])) start--;
        return input[..start] + insertion;
    }

    public void MoveCompletion(int delta) { if (SpecCompletions.Count == 0) return; CompletionIndex = (CompletionIndex + delta + SpecCompletions.Count) % SpecCompletions.Count; }

    /// <summary>Commits the highlighted candidate; returns false when the popup is closed so Enter can queue instead.</summary>
    public bool CommitCompletion()
    {
        if (!IsSpecCompletionOpen || SpecCompletions.Count == 0) return false;
        ToolSpecification = SpecCompletions[Math.Clamp(CompletionIndex, 0, SpecCompletions.Count - 1)].Insert;
        return true;
    }

    // ---------- Tool row actions (UX-03) ----------

    private Task UninstallToolVersionAsync(AppSettings snapshot, CancellationToken cancellationToken, ToolInfo tool)
    {
        return RunOperationAsync("卸载工具版本", async (s, ct) =>
        {
            var result = await mise.RunAsync(s, ["uninstall", tool.Name + "@" + tool.Version], Log, ct);
            result.EnsureSuccess();
            await RefreshCoreAsync(s, ct);
        });
    }

    private async Task ExportToolsAsync(AppSettings settings, CancellationToken cancellationToken)
    {
        var paths = AppPaths.Resolve(settings, appDirectory);
        var configs = await mise.RunAsync(settings, ["config", "ls", "--json"], cancellationToken: cancellationToken);
        configs.EnsureSuccess();
        var installedTools = await mise.GetToolsAsync(settings, cancellationToken);
        var files = ToolExport.WorkspaceFiles(paths, configs.StandardOutput);
        string content = ToolExport.Create(files, installedTools, Path.Combine(paths.ConfigDirectory, "cargo", "config.toml"));
        var dialog = new ToolExportDialog(content)
        {
            Owner = System.Windows.Application.Current.MainWindow
        };
        dialog.ShowDialog();
    }

    private sealed class QueueItemCommand(Action<QueuedTool> action) : ICommand
    {
        public event EventHandler? CanExecuteChanged { add { } remove { } }
        public bool CanExecute(object? parameter) => parameter is QueuedTool;
        public void Execute(object? parameter) { if (parameter is QueuedTool tool) action(tool); }
    }

    private sealed class QueueItemStringCommand(Action<string> action) : ICommand
    {
        public event EventHandler? CanExecuteChanged { add { } remove { } }
        public bool CanExecute(object? parameter) => parameter is string;
        public void Execute(object? parameter) { if (parameter is string spec) action(spec); }
    }

    private sealed class ToolRowCommand(Func<ToolInfo, Task> run, Func<bool>? canExecute) : ICommand
    {
        public event EventHandler? CanExecuteChanged { add => CommandManager.RequerySuggested += value; remove => CommandManager.RequerySuggested -= value; }
        public bool CanExecute(object? parameter) => parameter is ToolInfo && (canExecute?.Invoke() ?? true);
        public void Execute(object? parameter) { if (parameter is ToolInfo tool) run(tool); }
    }
}
