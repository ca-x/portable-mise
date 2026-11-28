using System.Collections.ObjectModel;
using System.Windows;
using PortableMise.Models;
using PortableMise.ViewModels;

namespace PortableMise;

public sealed class UpgradeRow : ObservableObject
{
    private bool selected = true;
    public UpgradeRow(OutdatedTool source) { Source = source; }
    public OutdatedTool Source { get; }
    public string Name => Source.Name;
    public string Current => Source.Current;
    public string Requested => string.IsNullOrWhiteSpace(Source.Requested) ? "—" : Source.Requested;
    public string Latest => Source.Latest;
    public bool Selected { get => selected; set => Set(ref selected, value); }
}

public partial class ToolUpgradeDialog : Window
{
    public ObservableCollection<UpgradeRow> Rows { get; }

    public ToolUpgradeDialog(IReadOnlyList<OutdatedTool> outdated)
    {
        InitializeComponent();
        Rows = [.. outdated.Select(tool => new UpgradeRow(tool))];
        DataContext = this;
        Loaded += (_, _) => Controls.Motion.PlayFadeIn(this);
    }

    public List<string> SelectedTools => Rows.Where(row => row.Selected).Select(row => row.Source.Name + "@" + row.Source.Latest).ToList();

    private void OnSelectAll(object sender, RoutedEventArgs e) { foreach (var row in Rows) row.Selected = true; }
    private void OnSelectNone(object sender, RoutedEventArgs e) { foreach (var row in Rows) row.Selected = false; }
    private void OnUpgrade(object sender, RoutedEventArgs e)
    {
        if (SelectedTools.Count == 0) return;
        DialogResult = true;
    }
}
