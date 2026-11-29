using Microsoft.Win32;
using PortableMise.Localization;

namespace PortableMise.Services;

/// <summary>Manages the per-user "launch at startup" registry entry under HKCU\...\CurrentVersion\Run.</summary>
public static class StartupLauncher
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "PortableMise";

    public static bool IsEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            return key?.GetValue(ValueName) is string value && value.Length > 0;
        }
        catch (System.Security.SecurityException) { return false; }
        catch (System.IO.IOException) { return false; }
    }

    /// <summary>Writes or removes the registry value. Always stores the current executable path,
    /// so re-enabling after a workspace move self-heals the stale entry.</summary>
    public static void SetEnabled(bool enabled)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        if (!enabled)
        {
            if (key.GetValue(ValueName) != null) key.DeleteValue(ValueName, false);
            return;
        }
        string exe = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "PortableMise.exe");
        if (!File.Exists(exe)) throw new InvalidOperationException(UiText.T("未找到当前程序文件，无法设置开机启动。"));
        key.SetValue(ValueName, "\"" + exe + "\"");
    }
}
