using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Reflection;
using System.Windows;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Threading;
using PortableMise.Localization;
using PortableMise.Models;
using PortableMise.Services;
using PortableMise.Theming;

namespace PortableMise.ViewModels;

public sealed partial class MainViewModel : ObservableObject, IDisposable
{
    public sealed record LanguageChoice(string Id, string Label);
    public IReadOnlyList<LanguageChoice> LanguageChoices { get; private set; } =
        [new("auto", UiText.T("跟随系统")), new("zh-CN", "简体中文"), new("en-US", "English")];
    private readonly string appDirectory;
    private readonly ISettingsStore store;
    private readonly IMiseService mise;
    private readonly IMiseInstaller installer;
    private readonly ITerminalIntegration terminal;
    private readonly IApplicationUpdater updater;
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly SemaphoreSlim settingsGate = new(1, 1);
    private readonly SemaphoreSlim firstRunGate = new(1, 1);
    internal SemaphoreSlim FirstRunReady => firstRunGate;
    private CancellationTokenSource? operation;
    private AppRelease? availableRelease;
    private DateTimeOffset? lastAutomaticAttempt;
    private AppSettings settings;
    private bool busy, installed, terminalConfigured, hasAppUpdate;
    private int page;
    private string version = UiText.T("未安装"), status = UiText.T("就绪"), detail = "";
    private string filter = "", specification = "", commandText = "doctor", logText = "";
    private string lastOperation = UiText.T("尚无操作"), appUpdateText = UiText.T("尚未检查桌面程序更新。");

    public MainViewModel(string root, AppSettings initialSettings, ISettingsStore settingsStore, IMiseService miseService,
        IMiseInstaller miseInstaller, ITerminalIntegration terminalIntegration, IApplicationUpdater applicationUpdater)
    {
        appDirectory = Path.GetFullPath(root);
        settings = initialSettings;
        store = settingsStore; mise = miseService; installer = miseInstaller; terminal = terminalIntegration; updater = applicationUpdater;
        FilteredTools = CollectionViewSource.GetDefaultView(Tools);
        FilteredTools.Filter = item => item is ToolInfo tool && (string.IsNullOrWhiteSpace(ToolFilter) ||
            tool.Name.Contains(ToolFilter, StringComparison.OrdinalIgnoreCase) || tool.Version.Contains(ToolFilter, StringComparison.OrdinalIgnoreCase));
        FilteredTools.GroupDescriptions.Add(new PropertyGroupDescription(nameof(ToolInfo.Name)));
        InitializeCommands();
        settings.PropertyChanged += OnSettingsChanged;
    }

    public AppSettings Settings { get => settings; private set { settings.PropertyChanged -= OnSettingsChanged; settings = value; settings.PropertyChanged += OnSettingsChanged; Notify(); NotifyPaths(); } }
    public ObservableCollection<ToolInfo> Tools { get; } = [];
    public ICollectionView FilteredTools { get; }
    public int ToolCount => Tools.Count;
    public string MiseVersion { get => version; private set => Set(ref version, value); }
    public bool IsInstalled { get => installed; private set { if (Set(ref installed, value)) NotifyMode(); } }
    public bool IsTerminalConfigured { get => terminalConfigured; private set { if (Set(ref terminalConfigured, value)) NotifyMode(); } }
    public bool NeedsSetup => !IsInstalled;
    public bool NeedsRestore => IsInstalled && !IsTerminalConfigured;
    public bool IsEnvironmentReady => IsInstalled && IsTerminalConfigured;
    public string PrimaryActionText => UiText.T(NeedsSetup ? "安装 mise" : NeedsRestore ? "恢复环境" : "更新环境");
    public ICommand PrimaryActionCommand => NeedsSetup ? InstallCommand : NeedsRestore ? RestoreCommand : UpdateAllCommand;
    public bool IsBusy { get => busy; private set { Set(ref busy, value); Notify(nameof(CanOperate)); CommandManager.InvalidateRequerySuggested(); } }
    public bool CanOperate => !IsBusy;
    public string StatusText { get => status; private set => Set(ref status, value); }
    public string StatusDetail { get => detail; private set => Set(ref detail, value); }
    public string LastOperation { get => lastOperation; private set => Set(ref lastOperation, value); }
    public string LogText { get => logText; private set => Set(ref logText, value); }
    public string ToolFilter { get => filter; set { if (Set(ref filter, value)) { FilteredTools.Refresh(); CommandManager.InvalidateRequerySuggested(); } } }
    public string ToolSpecification
    {
        get => specification;
        set
        {
            if (!Set(ref specification, value)) return;
            CommandManager.InvalidateRequerySuggested();
            ScheduleCompletionUpdate();
        }
    }
    public string CommandText { get => commandText; set => Set(ref commandText, value); }
    public bool HasAppUpdate { get => hasAppUpdate; private set => Set(ref hasAppUpdate, value); }
    public string AppUpdateText { get => appUpdateText; private set => Set(ref appUpdateText, value); }
    public string ApplicationVersion => Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "0.1.0";
    public string ResolvedMiseDirectory => ResolveDisplay(true);
    public string ResolvedToolsDirectory => ResolveDisplay(false);
    public string ProxyStatus => UiText.T(Settings.ProxyMode switch { ProxyMode.Custom => "自定义代理", ProxyMode.Disabled => "直连", _ => "系统代理" });
    public bool HasUpgradeSnapshots
    {
        get
        {
            try
            {
                var root = Path.Combine(AppPaths.Resolve(Settings, appDirectory).StateDirectory, "upgrade-snapshots");
                return Directory.Exists(root) && Directory.GetDirectories(root).Length > 0;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
        }
    }
    public CloseBehavior CloseBehaviorChoice
    {
        get => Settings.AskBeforeClosing ? CloseBehavior.Ask : Settings.CloseToTray ? CloseBehavior.Tray : CloseBehavior.Exit;
        set
        {
            Settings.AskBeforeClosing = value == CloseBehavior.Ask;
            if (value != CloseBehavior.Ask) Settings.CloseToTray = value == CloseBehavior.Tray;
            Notify();
        }
    }
    public int CurrentPage { get => page; set { if (Set(ref page, value)) Notify(nameof(PageTitle)); } }
    public string PageTitle => UiText.T(CurrentPage switch { 1 => "工具", 2 => "终端", 3 => "程序更新", 4 => "设置", _ => "环境" });
    public IReadOnlyList<ThemeChoice> ThemeChoices { get; } =
        [new("auto", UiText.T("跟随系统")), new("light", UiText.T("浅色")), new("dark", UiText.T("深色"))];
    public string ThemeChoice
    {
        get => Settings.Theme;
        set
        {
            if (Settings.Theme == value) return;
            var copy = Settings.Copy();
            copy.Theme = value;
            Settings = copy;
            ThemeManager.Apply(value);
        }
    }
    public bool StopOnInstallFailure { get => Settings.StopOnInstallFailure; set { var copy = Settings.Copy(); copy.StopOnInstallFailure = value; Settings = copy; } }
    public bool LaunchAtStartup
    {
        get => Settings.LaunchAtStartup;
        set
        {
            if (Settings.LaunchAtStartup == value) return;
            try
            {
                Services.StartupLauncher.SetEnabled(value);
                var copy = Settings.Copy();
                copy.LaunchAtStartup = value;
                Settings = copy;
                StatusText = value ? UiText.T("已开启开机启动。") : UiText.T("已关闭开机启动。");
            }
            catch (Exception error) { ReportError(error); }
        }
    }
    public event Action<StagedAppUpdate>? ApplicationUpdateReady;

    private void MergeTools(IReadOnlyList<ToolInfo> incoming)
    {
        static (string Name, string Version) Key(ToolInfo tool) => (tool.Name, tool.Version);
        var incomingByKey = incoming.ToDictionary(Key, tool => tool);
        bool changed = false;
        for (int index = Tools.Count - 1; index >= 0; index--)
        {
            var current = Tools[index];
            if (!incomingByKey.TryGetValue(Key(current), out var fresh))
            {
                Tools.RemoveAt(index);
                changed = true;
            }
            else if (!ToolInfoEquals(current, fresh))
            {
                Tools[index] = fresh;
                changed = true;
            }
        }
        foreach (var tool in incoming)
        {
            if (Tools.Any(existing => Key(existing) == Key(tool))) continue;
            int insertAt = Tools.Count;
            for (int index = 0; index < Tools.Count; index++)
            {
                var candidate = Tools[index];
                if (string.Compare(candidate.Name, tool.Name, StringComparison.OrdinalIgnoreCase) > 0
                    || (string.Equals(candidate.Name, tool.Name, StringComparison.OrdinalIgnoreCase) && string.Compare(candidate.Version, tool.Version, StringComparison.OrdinalIgnoreCase) > 0))
                {
                    insertAt = index;
                    break;
                }
            }
            Tools.Insert(insertAt, tool);
            changed = true;
        }
        if (changed) Notify(nameof(ToolCount));
    }

    private static bool ToolInfoEquals(ToolInfo left, ToolInfo right) =>
        left.Name == right.Name && left.Version == right.Version && left.Active == right.Active && left.Requested == right.Requested;

    private string ResolveDisplay(bool binary)
    {
        try { var paths = AppPaths.Resolve(Settings, appDirectory); return binary ? paths.MiseRoot : paths.ToolsRoot; }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or NotSupportedException) { return UiText.T("请检查路径设置"); }
    }
    private void NotifyPaths() { Notify(nameof(ResolvedMiseDirectory)); Notify(nameof(ResolvedToolsDirectory)); Notify(nameof(ProxyStatus)); }
    private void OnSettingsChanged(object? sender, PropertyChangedEventArgs e) { NotifyPaths(); Notify(nameof(CloseBehaviorChoice)); }
    private void NotifyMode()
    {
        Notify(nameof(NeedsSetup)); Notify(nameof(NeedsRestore)); Notify(nameof(IsEnvironmentReady));
        Notify(nameof(PrimaryActionText)); Notify(nameof(PrimaryActionCommand));
    }
    /// <summary>Re-evaluates user-visible strings after a runtime language change.</summary>
    public void RefreshForLanguageChange()
    {
        Notify(nameof(PageTitle));
        Notify(nameof(PrimaryActionText));
        Notify(nameof(ProxyStatus));
        Notify(nameof(StatusText));
        Notify(nameof(LastOperation));
        Notify(nameof(AppUpdateText));
        Notify(nameof(ToolInstallStatus));
        Notify(nameof(LanguageChoices));
    }

    public async Task MarkFirstRunCompleteAsync()
    {
        if (Settings.FirstRunCompleted) return;
        var copy = Settings.Copy();
        copy.FirstRunCompleted = true;
        await CommitSettingsAsync(copy, CancellationToken.None);
    }

    public async Task ShutdownAsync()
    {
        operation?.Cancel();
        await gate.WaitAsync();
        try { await settingsGate.WaitAsync(); settingsGate.Release(); }
        finally { gate.Release(); }
    }
    public void Dispose() { settings.PropertyChanged -= OnSettingsChanged; operation?.Cancel(); operation?.Dispose(); gate.Dispose(); settingsGate.Dispose(); }
}
