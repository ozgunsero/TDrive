using TelegramDrive.Mobile.Views;

namespace TelegramDrive.Mobile;

public partial class AppShell : Shell
{
    public AppShell()
    {
        InitializeComponent();
        Routing.RegisterRoute("login", typeof(LoginVaultPage));
        Routing.RegisterRoute("player", typeof(MediaPlayerPage));
    }
}
