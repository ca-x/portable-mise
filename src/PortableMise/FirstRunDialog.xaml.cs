using System.Collections.ObjectModel;
using System.Windows;
using PortableMise.Localization;
using PortableMise.Models;
using PortableMise.Services;
using PortableMise.ViewModels;

namespace PortableMise;

public sealed class FirstRunState : ObservableObject
{
    private string miseDirectory = "mise", toolsDirectory = "tools", proxyAddress = "http://127.0.0.1:7890", proxyFeedback = "";
    private ProxyMode proxyMode = ProxyMode.System;

    public ObservableCollection<ProxyMode> ProxyModes { get; } = [ProxyMode.System, ProxyMode.Disabled, ProxyMode.Custom];
    public ObservableCollection<WizardTool> QuickTools { get; } = [];
    public string MiseDirectory { get => miseDirectory; set => Set(ref miseDirectory, value); }
    public string ToolsDirectory { get => toolsDirectory; set => Set(ref toolsDirectory, value); }
    public ProxyMode ProxyMode { get => proxyMode; set => Set(ref proxyMode, value); }
    public string ProxyAddress { get => proxyAddress; set => Set(ref proxyAddress, value); }
    public string ProxyFeedback { get => proxyFeedback; set => Set(ref proxyFeedback, value); }
}

public sealed class WizardTool(string spec, string label) : ObservableObject
{
    private bool selected;
    public string Spec { get; } = spec;
    public string Label { get; } = label;
    public bool Selected { get => selected; set => Set(ref selected, value); }
}

/// <summary>Three-step first-run guide: directories, network, then a quick tool bundle.</summary>
public partial class FirstRunDialog : Window
{
    private readonly MainViewModel viewModel;
    private int step;
    public FirstRunState State { get; } = new();

    public FirstRunDialog(MainViewModel viewModel)
    {
        this.viewModel = viewModel;
        InitializeComponent();
        DataContext = State;
        foreach (var language in viewModel.QuickToolChoices)
            State.QuickTools.Add(new WizardTool(language.Id, language.Label));
        Loaded += (_, _) => Controls.Motion.PlayFadeIn(this);
        SetStep(0);
    }

    private void SetStep(int value)
    {
        step = Math.Clamp(value, 0, 2);
        Step1.Visibility = step == 0 ? Visibility.Visible : Visibility.Collapsed;
        Step2.Visibility = step == 1 ? Visibility.Visible : Visibility.Collapsed;
        Step3.Visibility = step == 2 ? Visibility.Visible : Visibility.Collapsed;
        StepTitle.Text = UiText.T(step switch { 0 => "第 1 步 · 选择目录", 1 => "第 2 步 · 网络", _ => "第 3 步 · 常用语言" });
        BackButton.IsEnabled = step > 0;
        NextButton.Content = step == 2 ? UiText.T("完成并安装") : UiText.T("下一步");
    }

    private void OnBack(object sender, RoutedEventArgs e) => SetStep(step - 1);

    private async void OnNext(object sender, RoutedEventArgs e)
    {
        if (step == 1)
        {
            State.ProxyFeedback = UiText.T("正在测试连接…");
            try
            {
                var probe = viewModel.Settings.Copy();
                probe.ProxyMode = State.ProxyMode;
                probe.ProxyAddress = State.ProxyAddress;
                var installer = new MiseInstaller(AppContext.BaseDirectory);
                string message = await installer.TestProxyAsync(probe);
                State.ProxyFeedback = UiText.T("连接正常。") + " " + message;
            }
            catch (Exception error)
            {
                State.ProxyFeedback = UiText.T("连接失败：") + ProxySupport.Sanitize(error.Message);
            }
        }
        if (step < 2) { SetStep(step + 1); return; }
        Complete();
    }

    private void OnSkip(object sender, RoutedEventArgs e)
    {
        _ = viewModel.MarkFirstRunCompleteAsync();
        Close();
    }

    private void Complete()
    {
        var configured = viewModel.Settings.Copy();
        configured.MiseDirectory = State.MiseDirectory;
        configured.ToolsDirectory = State.ToolsDirectory;
        configured.ProxyMode = State.ProxyMode;
        configured.ProxyAddress = State.ProxyAddress;
        var tools = State.QuickTools.Where(tool => tool.Selected).Select(tool => tool.Spec).ToList();
        Close();
        _ = viewModel.CompleteFirstRunAsync(configured, tools);
    }
}
