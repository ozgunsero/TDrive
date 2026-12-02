namespace TelegramDrive.Mobile.Services;

/// <summary>
/// Persists and applies the user's Material 3 theme preference via MAUI Preferences and <see cref="Application.UserAppTheme"/>.
/// </summary>
public sealed class MobileThemeService : IMobileThemeService
{
    private const string ThemePreferenceKey = "mobile_theme_mode";

    public const string SystemTheme = "System";
    public const string LightTheme = "Light";
    public const string DarkTheme = "Dark";

    public string CurrentTheme { get; private set; }

    public MobileThemeService()
    {
        string saved = Preferences.Default.Get(ThemePreferenceKey, SystemTheme);
        CurrentTheme = NormalizeTheme(saved);
    }

    public void ApplyTheme(string themeName)
    {
        string normalized = NormalizeTheme(themeName);
        CurrentTheme = normalized;
        Preferences.Default.Set(ThemePreferenceKey, normalized);

        AppTheme target = normalized switch
        {
            LightTheme => AppTheme.Light,
            DarkTheme => AppTheme.Dark,
            _ => AppTheme.Unspecified
        };

        if (Application.Current is { } app)
        {
            if (MainThread.IsMainThread)
            {
                app.UserAppTheme = target;
            }
            else
            {
                MainThread.BeginInvokeOnMainThread(() => app.UserAppTheme = target);
            }
        }
    }

    private static string NormalizeTheme(string? themeName)
    {
        if (string.Equals(themeName?.Trim(), LightTheme, StringComparison.OrdinalIgnoreCase))
        {
            return LightTheme;
        }

        if (string.Equals(themeName?.Trim(), DarkTheme, StringComparison.OrdinalIgnoreCase))
        {
            return DarkTheme;
        }

        return SystemTheme;
    }
}
