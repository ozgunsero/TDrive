using TelegramDrive.Mobile.ViewModels;

namespace TelegramDrive.Mobile.Views;

public partial class FilesPage : ContentPage
{
    private readonly FilesViewModel _viewModel;

    public FilesPage(FilesViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        BindingContext = _viewModel;
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        try
        {
            await _viewModel.InitializeAsync();
        }
        catch
        {
            // ViewModel handles status messaging on failures.
        }
    }

    private async void OnFileSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (sender is CollectionView cv && e.CurrentSelection.FirstOrDefault() is FileItemViewModel item)
        {
            cv.SelectedItem = null;
            await _viewModel.OpenItemCommand.ExecuteAsync(item);
        }
    }

    private async void OnPinSwipeInvoked(object? sender, EventArgs e)
    {
        if (sender is BindableObject { BindingContext: FileItemViewModel item })
        {
            await _viewModel.ToggleOfflinePinCommand.ExecuteAsync(item);
        }
    }

    private async void OnRenameSwipeInvoked(object? sender, EventArgs e)
    {
        if (sender is BindableObject { BindingContext: FileItemViewModel item })
        {
            await _viewModel.RenameItemCommand.ExecuteAsync(item);
        }
    }

    private async void OnMoveSwipeInvoked(object? sender, EventArgs e)
    {
        if (sender is BindableObject { BindingContext: FileItemViewModel item })
        {
            await _viewModel.MoveItemCommand.ExecuteAsync(item);
        }
    }

    private async void OnShareSwipeInvoked(object? sender, EventArgs e)
    {
        if (sender is BindableObject { BindingContext: FileItemViewModel item })
        {
            await _viewModel.DownloadAndShareCommand.ExecuteAsync(item);
        }
    }

    private async void OnDeleteSwipeInvoked(object? sender, EventArgs e)
    {
        if (sender is BindableObject { BindingContext: FileItemViewModel item })
        {
            await _viewModel.DeleteItemCommand.ExecuteAsync(item);
        }
    }

    private async void OnMoreActionsClicked(object? sender, EventArgs e)
    {
        if (sender is not BindableObject { BindingContext: FileItemViewModel item })
        {
            return;
        }

        List<string> actions = ["Aç"];
        if (!item.IsFolder)
        {
            actions.Add(item.IsPinned ? "Çevrimdışı Sabiti Kaldır" : "Çevrimdışı Sabitle");
            actions.Add("Paylaş");
        }

        actions.Add("Yeniden Adlandır");
        actions.Add("Taşı");

        string? choice = await DisplayActionSheet(
            item.Name,
            "İptal",
            "Sil",
            actions.ToArray());

        switch (choice)
        {
            case "Aç":
                await _viewModel.OpenItemCommand.ExecuteAsync(item);
                break;
            case "Çevrimdışı Sabitle":
            case "Çevrimdışı Sabiti Kaldır":
                await _viewModel.ToggleOfflinePinCommand.ExecuteAsync(item);
                break;
            case "Paylaş":
                await _viewModel.DownloadAndShareCommand.ExecuteAsync(item);
                break;
            case "Yeniden Adlandır":
                await _viewModel.RenameItemCommand.ExecuteAsync(item);
                break;
            case "Taşı":
                await _viewModel.MoveItemCommand.ExecuteAsync(item);
                break;
            case "Sil":
                await _viewModel.DeleteItemCommand.ExecuteAsync(item);
                break;
        }
    }
}
