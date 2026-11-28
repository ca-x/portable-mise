using Microsoft.Win32;

namespace PortableMise.Theming;

/// <summary>Swaps the token dictionary at runtime and reads the system app theme for "auto".</summary>
public static class ThemeManager
{
    private static bool systemDark;

    public static bool IsDark { get; private set; }
    public static event Action? ThemeChanged;

    public static void Apply(string theme)
    {
        IsDark = theme switch
        {
            "dark" => true,
            "light" => false,
            _ => ReadSystemDark(),
        };
        var application = System.Windows.Application.Current;
        if (application == null) return;
        // The tokens dictionary may sit at any depth depending on how App.xaml merges dictionaries; find and replace it.
        ReplaceTokens(application.Resources, IsDark);
        ThemeChanged?.Invoke();
    }

    private static bool ReplaceTokens(System.Windows.ResourceDictionary dictionary, bool dark)
    {
        var source = new Uri($"pack://application:,,,/PortableMise;component/Themes/Tokens.{(dark ? "Dark" : "Light")}.xaml");
        for (int index = 0; index < dictionary.MergedDictionaries.Count; index++)
        {
            var child = dictionary.MergedDictionaries[index];
            string? path = child.Source?.OriginalString;
            if (path != null && (path.EndsWith("Tokens.Light.xaml", StringComparison.OrdinalIgnoreCase) || path.EndsWith("Tokens.Dark.xaml", StringComparison.OrdinalIgnoreCase)))
            {
                dictionary.MergedDictionaries[index] = new System.Windows.ResourceDictionary { Source = source };
                return true;
            }
            if (ReplaceTokens(child, dark)) return true;
        }
        return false;
    }

    public static bool ReadSystemDark()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("AppsUseLightTheme") is int light && light == 0;
        }
        catch (System.Security.SecurityException) { return false; }
        catch (System.IO.IOException) { return false; }
    }

    /// <summary>Subscribes to system theme changes so "auto" workspaces re-apply automatically.</summary>
    public static void ListenForSystemChanges(Func<string> themeProvider, System.Windows.Threading.Dispatcher dispatcher)
    {
        systemDark = ReadSystemDark();
        SystemEvents.UserPreferenceChanged += (_, args) =>
        {
            if (args.Category != UserPreferenceCategory.General) return;
            bool dark = ReadSystemDark();
            if (dark == systemDark) return;
            systemDark = dark;
            if (themeProvider() == "auto")
                dispatcher.BeginInvoke(() => Apply("auto"));
        };
    }
}
