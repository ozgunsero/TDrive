using System.Windows;

namespace TelegramDrive.Desktop.Services;

public interface IThemeService
{
    bool IsDarkTheme { get; }

    void ApplyTheme(bool dark);
}

/// <summary>
/// Switches between Dark and Light WPF ResourceDictionaries at runtime.
/// </summary>
public sealed class ThemeService : IThemeService
{
    private const string DarkThemeUri = "pack://application:,,,/Themes/DarkTheme.xaml";
    private const string LightThemeUri = "pack://application:,,,/Themes/LightTheme.xaml";

    public bool IsDarkTheme { get; private set; } = true;

    public void ApplyTheme(bool dark)
    {
        IsDarkTheme = dark;
        System.Windows.Application? app = System.Windows.Application.Current;
        if (app is null)
        {
            return;
        }

        string targetUri = dark ? DarkThemeUri : LightThemeUri;
        var merged = app.Resources.MergedDictionaries;

        ResourceDictionary? existing = merged.FirstOrDefault(d =>
            d.Source is not null &&
            (d.Source.OriginalString.EndsWith("DarkTheme.xaml", StringComparison.OrdinalIgnoreCase) ||
             d.Source.OriginalString.EndsWith("LightTheme.xaml", StringComparison.OrdinalIgnoreCase)));

        var replacement = new ResourceDictionary { Source = new Uri(targetUri, UriKind.Absolute) };
        if (existing is not null)
        {
            int idx = merged.IndexOf(existing);
            merged[idx] = replacement;
        }
        else
        {
            merged.Insert(0, replacement);
        }
    }
}
