using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace PortableMise.Controls;

/// <summary>Closes the enclosing popup when the attached element is clicked (menu-item pattern).</summary>
public static class PopupCloser
{
    public static readonly DependencyProperty CloseOnClickProperty = DependencyProperty.RegisterAttached(
        "CloseOnClick", typeof(bool), typeof(PopupCloser), new PropertyMetadata(false, OnChanged));
    public static void SetCloseOnClick(DependencyObject target, bool value) => target.SetValue(CloseOnClickProperty, value);
    public static bool GetCloseOnClick(DependencyObject target) => (bool)target.GetValue(CloseOnClickProperty);

    private static void OnChanged(DependencyObject target, DependencyPropertyChangedEventArgs e)
    {
        if (target is not Button button) return;
        if ((bool)e.OldValue) button.Click -= OnClick;
        if ((bool)e.NewValue) button.Click += OnClick;
    }

    private static void OnClick(object sender, RoutedEventArgs e)
    {
        DependencyObject? current = sender as DependencyObject;
        while (current != null && current is not Popup)
            current = current is Visual ? VisualTreeHelper.GetParent(current) : LogicalTreeHelper.GetParent(current);
        if (current is Popup popup) popup.IsOpen = false;
    }
}
