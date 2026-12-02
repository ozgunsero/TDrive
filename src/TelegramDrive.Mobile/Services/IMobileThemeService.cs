namespace TelegramDrive.Mobile.Services;

/// <summary>
/// Manages Material 3 Light/Dark/System theme selection and persistence for the mobile app.
/// </summary>
public interface IMobileThemeService
{
    /// <summary>
    /// Gets the active theme name ("System", "Light", or "Dark").
    /// </summary>
    string CurrentTheme { get; }

    /// <summary>
    /// Applies the specified theme ("System", "Light", or "Dark") to <see cref="Application.UserAppTheme"/> and persists it.
    /// </summary>
    void ApplyTheme(string themeName);
}
