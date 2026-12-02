using TelegramDrive.Mobile.ViewModels;

namespace TelegramDrive.Mobile.Views;

public partial class LoginVaultPage : ContentPage
{
    private readonly LoginVaultViewModel _viewModel;

    public LoginVaultPage(LoginVaultViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        BindingContext = _viewModel;
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        await _viewModel.InitializeCommand.ExecuteAsync(null);
    }
}
