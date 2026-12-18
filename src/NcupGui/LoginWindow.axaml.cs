using Avalonia.Controls;
using Avalonia.Interactivity;
using NextcloudUploader;

namespace NcupGui;

public partial class LoginWindow : Window
{
    CancellationTokenSource? _cts;

    public LoginWindow() : this(null) { }

    public LoginWindow(AppConfig? current)
    {
        InitializeComponent();
        ServerBox.Text = current?.ServerUrl;
        UserBox.Text = current?.LoginName;
        InsecureBox.IsChecked = current?.AllowInvalidCertificate ?? false;
        Closed += (_, _) => _cts?.Cancel();
    }

    bool CheckServer(out string server)
    {
        server = ServerBox.Text?.Trim() ?? "";
        if (server.Length > 0) return true;
        StatusText.Text = "Bitte die Adresse der Nextcloud eingeben.";
        return false;
    }

    void SetBusy(bool busy, string text)
    {
        Busy.IsVisible = busy;
        BrowserButton.IsEnabled = !busy;
        StatusText.Text = text;
    }

    async void OnBrowserLogin(object? s, RoutedEventArgs e)
    {
        if (!CheckServer(out var server)) return;
        _cts?.Cancel();
        _cts = new CancellationTokenSource();
        var insecure = InsecureBox.IsChecked == true;
        SetBusy(true, "Verbinde …");
        try
        {
            var r = await NextcloudClient.LoginFlowAsync(server, insecure, url =>
            {
                Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    StatusText.Text = "Bitte im Browser anmelden und „Zugriff gewähren“ klicken. Warte auf Bestätigung …";
                    LinkText.Text = "Falls sich kein Browser öffnet: " + url;
                });
                NextcloudClient.OpenBrowser(url);
            }, _cts.Token);
            await Finish(r.Server, r.LoginName, r.AppPassword, insecure);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { SetBusy(false, "Anmeldung fehlgeschlagen: " + MainViewModel.ErrorText(ex)); }
    }

    async void OnManualLogin(object? s, RoutedEventArgs e)
    {
        if (!CheckServer(out var server)) return;
        if (string.IsNullOrWhiteSpace(UserBox.Text) || string.IsNullOrEmpty(PasswordBox.Text))
        {
            StatusText.Text = "Bitte Benutzername und App-Passwort eingeben.";
            return;
        }
        SetBusy(true, "Prüfe Zugangsdaten …");
        try { await Finish(server, UserBox.Text.Trim(), PasswordBox.Text, InsecureBox.IsChecked == true); }
        catch (Exception ex) { SetBusy(false, "Anmeldung fehlgeschlagen: " + MainViewModel.ErrorText(ex)); }
    }

    async Task Finish(string server, string login, string password, bool insecure)
    {
        var (cfg, name) = await NextcloudClient.VerifyAndSaveAsync(server, login, password, insecure, CancellationToken.None);
        SetBusy(false, $"Angemeldet als {name}.");
        Close(cfg);
    }

    void OnCancel(object? s, RoutedEventArgs e) => Close(null);
}
