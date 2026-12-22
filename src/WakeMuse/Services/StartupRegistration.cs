namespace WakeMuse.Services;

/// <summary>Windows の起動時に常駐させる登録。</summary>
public static class StartupRegistration
{
    public static void Apply(bool enabled)
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Run", writable: true);
            if (enabled && Environment.ProcessPath is { } exe)
                key?.SetValue("wake-muse", $"\"{exe}\" --tray");
            else key?.DeleteValue("wake-muse", throwOnMissingValue: false);
        }
        catch (Exception ex) { Log.Write("startup registration: " + ex.Message); }
    }
}
