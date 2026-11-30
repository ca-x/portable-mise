using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using PortableMise.ViewModels;

namespace PortableMise.Views;

public partial class Tools : ResourceDictionary
{
    public Tools() => InitializeComponent();

    private void SelectCompletion(object sender, MouseButtonEventArgs e)
    {
        if (sender is not ListBox { Tag: TextBox editor, DataContext: MainViewModel model } list ||
            e.OriginalSource is not DependencyObject source ||
            ItemsControl.ContainerFromElement(list, source) is not ListBoxItem { Content: MainViewModel.CompletionItem item })
            return;

        e.Handled = true;
        if (!model.ApplyCompletion(item)) return;
        editor.Focus();
        editor.CaretIndex = editor.Text.Length;
    }
}
