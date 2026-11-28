using System.ComponentModel;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using PortableMise.Localization;
using PortableMise.Models;
using PortableMise.Services;

namespace PortableMise;

public partial class LanguageMirrorsDialog : Window
{
    private readonly LanguageMirrorWorkspace workspace;
    private readonly bool canEdit;
    private CancellationTokenSource? readCancellation;
    private CancellationTokenSource? applyCancellation;
    private bool closeRequested;

    public bool AppliedChanges { get; private set; }

    public LanguageMirrorsDialog(AppPaths paths, AppSettings settings, IMiseService mise, string? toolId = null,
        bool allowWorkspaceEdits = true)
    {
        workspace = new LanguageMirrorWorkspace(paths, settings, mise);
        dialogSettings = settings;
        canEdit = allowWorkspaceEdits && File.Exists(paths.MiseExecutable);
        InitializeComponent();
        Loaded += (_, _) => Controls.Motion.PlayFadeIn(this);
        var profiles = toolId is null ? LanguageMirrorCatalog.All : LanguageMirrorCatalog.ForTool(toolId);
        ProfileBox.ItemsSource = profiles.Select(profile => new ProfileChoice(UiText.T(profile.Label), profile)).ToArray();
        ProfileBox.SelectedIndex = 0;
        if (!canEdit) StatusText.Text = UiText.T("安装 mise 后，且没有任务运行时可修改。");
    }

    // ---------- FN-02: mirror latency probe with a 10 minute cache ----------

    private static readonly Dictionary<string, (DateTimeOffset At, Dictionary<string, long?> Latency)> SpeedCache = new(StringComparer.OrdinalIgnoreCase);

    private async void OnSpeedTest(object sender, RoutedEventArgs e)
    {
        if (ProfileBox.SelectedItem is not ProfileChoice choice || !canEdit) return;
        if (SpeedCache.TryGetValue(choice.Profile.Id, out var cached) && DateTimeOffset.UtcNow - cached.At < TimeSpan.FromMinutes(10))
        {
            ApplySpeedLabels(choice, cached.Latency);
            return;
        }
        SpeedButtonState(false);
        StatusText.Text = UiText.T("正在测试镜像延迟…");
        var settings = dialogSettings;
        using var client = BuildProbeClient(settings);
        var results = await Task.WhenAll(choice.Profile.Presets.Select(async preset =>
        {
            string url = preset.Values.FirstOrDefault() ?? "";
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return (preset.Id, (long?)null);
            var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            var clock = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                using var response = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                clock.Stop();
                return (preset.Id, (long?)clock.ElapsedMilliseconds);
            }
            catch (Exception) { return (preset.Id, (long?)null); }
        }));
        var latency = results.ToDictionary(item => item.Item1, item => item.Item2);
        SpeedCache[choice.Profile.Id] = (DateTimeOffset.UtcNow, latency);
        ApplySpeedLabels(choice, latency);
        SpeedButtonState(true);
    }

    private void SpeedButtonState(bool enabled)
    {
        foreach (var button in new[] { SpeedTestButton, RecommendButton })
            button.IsEnabled = enabled && SpeedCache.ContainsKey(((ProfileChoice)ProfileBox.SelectedItem).Profile.Id);
        SpeedTestButton.IsEnabled = enabled;
    }

    private void ApplySpeedLabels(ProfileChoice choice, Dictionary<string, long?> latency)
    {
        var usable = latency.Where(pair => pair.Value.HasValue).OrderBy(pair => pair.Value).ToList();
        string bestId = usable.FirstOrDefault().Key ?? "";
        PresetBox.ItemsSource = choice.Profile.Presets
            .Select(preset =>
            {
                string label = UiText.T(preset.Label);
                if (latency.TryGetValue(preset.Id, out var ms))
                    label += ms.HasValue ? UiText.F("  ·  {0} ms", ms.Value) : UiText.T("  ·  超时");
                if (preset.Id == bestId) label = UiText.T("（最快）") + label;
                return new PresetChoice(label, preset);
            }).ToArray();
        SpeedResultsText.Text = usable.Count == 0
            ? UiText.T("全部镜像均未在 4 秒内响应，请检查网络或代理。")
            : UiText.F("最快：{0}（{1} ms）", usable[0].Key, usable[0].Value);
        RecommendButton.IsEnabled = usable.Count > 0;
        StatusText.Text = "";
    }

    private void OnUseRecommended(object sender, RoutedEventArgs e)
    {
        if (SpeedCache.TryGetValue(((ProfileBox.SelectedItem as ProfileChoice)?.Profile.Id ?? ""), out var cached) && PresetBox.ItemsSource is IEnumerable<PresetChoice> choices)
        {
            var fastest = choices.Where(item => cached.Latency.TryGetValue(item.Preset.Id, out var ms) && ms.HasValue)
                .OrderBy(item => cached.Latency[item.Preset.Id]).FirstOrDefault();
            if (fastest != null) PresetBox.SelectedItem = fastest;
        }
    }

    private static HttpClient BuildProbeClient(AppSettings settings)
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = System.Net.DecompressionMethods.All,
            AllowAutoRedirect = true,
            ConnectTimeout = TimeSpan.FromSeconds(4),
        };
        if (settings.ProxyMode == ProxyMode.Custom && Uri.TryCreate(settings.ProxyAddress, UriKind.Absolute, out var proxyUri))
            handler.Proxy = new System.Net.WebProxy(proxyUri);
        else if (settings.ProxyMode == ProxyMode.Disabled)
            handler.UseProxy = false;
        return new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(6) };
    }

    private readonly AppSettings dialogSettings;
    private sealed record ProfileChoice(string Label, LanguageMirrorProfile Profile);
    private sealed record PresetChoice(string Label, LanguageMirrorPreset Preset);

    private async void ProfileChanged(object sender, SelectionChangedEventArgs e)
    {
        readCancellation?.Cancel();
        if (canEdit) StatusText.Text = "";
        CurrentText.Visibility = Visibility.Collapsed;
        var choice = ProfileBox.SelectedItem as ProfileChoice;
        DescriptionText.Text = UiText.T(choice?.Profile.Description ?? "");
        PresetBox.ItemsSource = choice?.Profile.Presets
            .Select(preset => new PresetChoice(UiText.T(preset.Label), preset)).ToArray();
        UpdatePreview();
        if (choice is null || !canEdit) return;

        var cancellation = new CancellationTokenSource();
        readCancellation = cancellation;
        try
        {
            string? id = await workspace.ReadPresetIdAsync(choice.Profile, cancellation.Token);
            if (cancellation.IsCancellationRequested || !ReferenceEquals(ProfileBox.SelectedItem, choice) || id is null) return;
            var match = PresetBox.Items.OfType<PresetChoice>().FirstOrDefault(item => item.Preset.Id == id);
            if (match is null) return;
            CurrentText.Text = UiText.F("当前预设：{0}", match.Label);
            CurrentText.Visibility = Visibility.Visible;
            if (PresetBox.SelectedItem is null) PresetBox.SelectedItem = match;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (!cancellation.IsCancellationRequested && ReferenceEquals(ProfileBox.SelectedItem, choice))
                StatusText.Text = ProxySupport.Sanitize(error.Message);
        }
        finally
        {
            if (readCancellation == cancellation) readCancellation = null;
            cancellation.Dispose();
        }
    }

    private void PresetChanged(object sender, SelectionChangedEventArgs e) => UpdatePreview();

    private void UpdatePreview()
    {
        var profile = (ProfileBox.SelectedItem as ProfileChoice)?.Profile;
        var preset = (PresetBox.SelectedItem as PresetChoice)?.Preset;
        ApplyButton.IsEnabled = canEdit && applyCancellation is null && profile is not null && preset is not null;
        if (profile is null || preset is null)
        {
            PreviewBox.Text = UiText.T("选择一个镜像预设以查看配置。");
            return;
        }
        PreviewBox.Text = string.Join(Environment.NewLine, preset.Values.Select((value, index) =>
        {
            string display = string.IsNullOrWhiteSpace(value) ? UiText.T("恢复客户端默认源") : value;
            return index < profile.Keys.Length && !string.IsNullOrEmpty(profile.Keys[index])
                ? $"{profile.Keys[index]} = {display}"
                : display;
        }));
    }

    private async void ApplyMirror(object sender, RoutedEventArgs e)
    {
        if (!canEdit || applyCancellation is not null ||
            ProfileBox.SelectedItem is not ProfileChoice profile ||
            PresetBox.SelectedItem is not PresetChoice preset) return;

        readCancellation?.Cancel();
        UpdatePreview();
        var cancellation = new CancellationTokenSource();
        applyCancellation = cancellation;
        ProfileBox.IsEnabled = PresetBox.IsEnabled = ApplyButton.IsEnabled = false;
        StatusText.Text = UiText.T("正在应用镜像…");
        try
        {
            var result = await workspace.ApplyAsync(profile.Profile, preset.Preset, cancellation.Token);
            AppliedChanges = true;
            StatusText.Text = UiText.T("已保存到便携工作区。");
            CurrentText.Text = UiText.F("当前预设：{0}", preset.Label);
            CurrentText.Visibility = Visibility.Visible;
            if (result.Files.Count > 0)
            {
                string files = string.Join(Environment.NewLine + Environment.NewLine,
                    result.Files.Select(file => $"{file.Path}{Environment.NewLine}{UiText.T(file.Instructions)}"));
                PreviewBox.AppendText(Environment.NewLine + Environment.NewLine + files);
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            StatusText.Text = UiText.T("已取消。");
        }
        catch (Exception error)
        {
            StatusText.Text = ProxySupport.Sanitize(error.Message);
        }
        finally
        {
            applyCancellation = null;
            cancellation.Dispose();
            ProfileBox.IsEnabled = PresetBox.IsEnabled = true;
            ApplyButton.IsEnabled = canEdit;
            if (closeRequested) Close();
        }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        readCancellation?.Cancel();
        if (applyCancellation is null) return;
        e.Cancel = true;
        closeRequested = true;
        applyCancellation.Cancel();
    }
}
