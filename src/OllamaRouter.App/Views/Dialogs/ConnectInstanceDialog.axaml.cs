using Avalonia.Controls;
using Avalonia.Interactivity;

namespace OllamaRouter.App.Views.Dialogs;

public sealed record ConnectInstanceResult(bool IsLocal, string? RemoteUrl, string? RemoteApiKey);

public partial class ConnectInstanceDialog : Window
{
    public ConnectInstanceDialog()
    {
        InitializeComponent();
    }

    public ConnectInstanceDialog(string? currentRemoteUrl, string? currentApiKey, bool isLocal)
    {
        InitializeComponent();
        if (isLocal)
        {
            LocalRadio.IsChecked = true;
        }
        else
        {
            RemoteRadio.IsChecked = true;
        }

        if (!string.IsNullOrWhiteSpace(currentRemoteUrl))
        {
            RemoteUrlBox.Text = currentRemoteUrl;
        }
        if (!string.IsNullOrWhiteSpace(currentApiKey))
        {
            RemoteKeyBox.Text = currentApiKey;
        }
    }

    private void OnConnectClick(object? sender, RoutedEventArgs e)
    {
        var isLocal = LocalRadio.IsChecked == true;
        var url = RemoteUrlBox.Text?.Trim();
        var key = RemoteKeyBox.Text;

        if (!isLocal)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            {
                ShowError("The remote URL must be an absolute http(s) URI.");
                return;
            }

            if (string.IsNullOrWhiteSpace(key))
            {
                ShowError("An API key is required for remote connections.");
                return;
            }
        }

        ErrorBanner.IsVisible = false;
        ErrorText.Text = string.Empty;
        Close(new ConnectInstanceResult(isLocal, url, key));
    }

    private void ShowError(string message)
    {
        ErrorText.Text = message;
        ErrorBanner.IsVisible = true;
    }

    private void OnCancelClick(object? sender, RoutedEventArgs e)
    {
        Close(null);
    }
}

