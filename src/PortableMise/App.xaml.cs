using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Threading;
using PortableMise.Localization;
using PortableMise.Models;
using PortableMise.Services;
using PortableMise.ViewModels;

namespace PortableMise;

public partial class App : System.Windows.Application
{
    private MainViewModel? viewModel;
    private TrayController? tray;
    private Mutex? instanceMutex;
    private DispatcherTimer? updateTimer;
    private bool exiting, shutdownStarted, choosingClose;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        try
        {
            if (await ApplicationUpdater.TryApplyUpdateModeAsync(e.Args)) { Shutdown(); return; }
            string root = AppContext.BaseDirectory;
            string key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(root).ToLowerInvariant())))[..24];
            instanceMutex = new Mutex(true, "Local\\PortableMise-" + key, out bool firstInstance);
            var store = new SettingsStore(root);
            if (!firstInstance)
            {
                instanceMutex.Dispose();
                instanceMutex = null;
                try { UiText.Configure(store.Load().Language); } catch (InvalidDataException) { }
                System.Windows.MessageBox.Show(UiText.T("此工作区已在运行，请从系统托盘打开。"), UiText.T("mise工具箱"));
                Shutdown();
                return;
            }
            var settings = store.Load();
            if (settings.LaunchAtStartup) { try { Services.StartupLauncher.SetEnabled(true); } catch { } }
            UiText.Configure(settings.Language);
            PortableMise.Theming.ThemeManager.Apply(settings.Theme);
            var mise = new MiseService(root);
            var terminal = new TerminalIntegration(root, mise);
            var installer = new MiseInstaller(root);
            var updater = new ApplicationUpdater(root);
            viewModel = new MainViewModel(root, settings, store, mise, installer, terminal, updater);
            viewModel.LanguageChanged += RestartMainWindow;
            viewModel.ApplicationUpdateReady += async update => {
                try { updater.LaunchApply(update); await RequestExitAsync(); }
                catch (Exception error) { ShowError(error); }
            };
            CreateMainWindow();
            PortableMise.Theming.ThemeManager.ThemeChanged += () => Dispatcher.BeginInvoke(() => tray?.RefreshTheme());
            PortableMise.Theming.ThemeManager.ListenForSystemChanges(() => viewModel.Settings.Theme, Dispatcher);
            DispatcherUnhandledException += (_, args) => { ShowError(args.Exception); args.Handled = true; };
            SessionEnding += (_, _) => { exiting = true; viewModel.CancelCommand.Execute(null); };
            await viewModel.InitializeAsync();
            updateTimer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(1) };
            updateTimer.Tick += async (_, _) => { if (viewModel != null && !shutdownStarted) await viewModel.CheckAutomaticUpdatesAsync(); };
            updateTimer.Start();
            await viewModel.CheckAutomaticUpdatesAsync();
            if (!viewModel.Settings.FirstRunCompleted && !viewModel.IsInstalled)
                viewModel.ShowFirstRunCommand.Execute(null);
        }
        catch (Exception error) { ShowError(error); exiting = true; Shutdown(1); }
    }

    private void CreateMainWindow()
    {
        if (viewModel == null) return;
        var window = new MainWindow { DataContext = viewModel };
        MainWindow = window;
        tray ??= new TrayController(ShowWindow, async () => await RequestExitAsync());
        window.Closing += OnWindowClosing;
        window.StateChanged += (_, _) => {
            if (window.WindowState == WindowState.Minimized && viewModel.Settings.MinimizeToTray) window.Hide();
        };
        window.Show();
    }

    /// <summary>Rebuilds the shell after a UI-language change so loc:Tr re-evaluates (UX-06).</summary>
    private void RestartMainWindow()
    {
        if (MainWindow is not MainWindow old || viewModel == null || shutdownStarted) return;
        old.Closing -= OnWindowClosing;
        old.Hide();
        CreateMainWindow();
        viewModel.RefreshForLanguageChange();
        old.Close();
    }

    private async void OnWindowClosing(object? sender, CancelEventArgs e)
    {
        if (exiting) return;
        e.Cancel = true;
        if (choosingClose || viewModel == null) return;
        choosingClose = true;
        try
        {
            bool closeToTray = viewModel.Settings.CloseToTray;
            if (viewModel.Settings.AskBeforeClosing)
            {
                var dialog = new CloseChoiceDialog { Owner = MainWindow };
                dialog.ShowDialog();
                if (dialog.CloseToTrayChoice is not bool choice || shutdownStarted) return;
                closeToTray = choice;
                if (dialog.RememberChoice)
                    try { await viewModel.RememberCloseChoiceAsync(choice); }
                    catch (Exception error) { ShowError(error); }
            }
            if (closeToTray) MainWindow?.Hide();
            else await RequestExitAsync();
        }
        finally { choosingClose = false; }
    }
    private void ShowWindow()
    {
        if (MainWindow == null) return;
        MainWindow.Show(); MainWindow.WindowState = WindowState.Normal; MainWindow.Activate();
    }
    private async Task RequestExitAsync()
    {
        if (shutdownStarted) return;
        shutdownStarted = true;
        updateTimer?.Stop();
        if (viewModel != null) await viewModel.ShutdownAsync();
        exiting = true;
        Shutdown();
    }
    private static void ShowError(Exception error) => System.Windows.MessageBox.Show(ProxySupport.Sanitize(error.Message), UiText.T("mise工具箱"), MessageBoxButton.OK, MessageBoxImage.Error);
    protected override void OnExit(ExitEventArgs e)
    {
        updateTimer?.Stop();
        tray?.Dispose();
        viewModel?.Dispose();
        if (instanceMutex != null) { instanceMutex.ReleaseMutex(); instanceMutex.Dispose(); }
        base.OnExit(e);
    }
}
