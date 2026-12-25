using Avalonia.Controls;
using Avalonia.Interactivity;
using NextcloudUploader;

namespace NcupGui;

public partial class SettingsWindow : Window
{
    readonly MainViewModel _vm;
    readonly AppConfig _cfg;

    public SettingsWindow() : this(new MainViewModel()) { }

    public SettingsWindow(MainViewModel vm)
    {
        _vm = vm;
        _cfg = vm.Config ?? new AppConfig();
        InitializeComponent();

        var app = App.Current;
        MinTray.IsEnabled = app.TrayAvailable;
        MinBackground.IsVisible = app.BackgroundModeAvailable;
        switch (_cfg.MinimizeAction)
        {
            case "tray" when app.TrayAvailable: MinTray.IsChecked = true; break;
            case "background" when app.BackgroundModeAvailable: MinBackground.IsChecked = true; break;
            case "tray" when app.BackgroundModeAvailable: MinBackground.IsChecked = true; break;
            default: MinNone.IsChecked = true; break;
        }

        if (DesktopIntegration.IsLinux && !app.TrayAvailable)
        {
            GnomeHint.IsVisible = true;
            GnomeHintText.Text = DesktopIntegration.IsGnome
                ? "GNOME hat von Haus aus keinen Tray-Bereich. Als Alternative kann das Programm im Hintergrund " +
                  "weiterlaufen und den Fortschritt per Benachrichtigung melden. Wer trotzdem ein Tray-Symbol möchte, " +
                  "installiert die GNOME-Erweiterung „AppIndicator and KStatusNotifierItem Support“ " +
                  "(Paket gnome-shell-extension-appindicator) und startet das Programm neu."
                : "Diese Desktop-Umgebung stellt keinen Tray-Bereich (StatusNotifierItem) bereit.";
        }

        OverwriteBox.IsChecked = vm.Overwrite;
        PreventSleepBox.IsChecked = vm.PreventSleep;
        StatusBarBox.IsChecked = _cfg.ShowStatusBar;
        LayoutStacked.IsChecked = _cfg.MainLayout == "stacked";
        LayoutSide.IsChecked = !LayoutStacked.IsChecked;
        CloseToTray.IsChecked = _cfg.CloseToTrayWhileUploading;
        CloseToTray.IsEnabled = app.TrayAvailable || app.BackgroundModeAvailable;
        NotifyFinished.IsChecked = _cfg.NotifyWhenFinished;
        ChunkSize.Value = _cfg.ChunkSizeMb;
        ConfigPath.Text = "Einstellungen: " + Storage.ConfigLocation;

        LinuxPanel.IsVisible = DesktopIntegration.IsLinux;
        UpdateDesktopEntry();
    }

    void UpdateDesktopEntry()
    {
        var has = DesktopIntegration.HasDesktopEntry;
        DesktopEntryButton.Content = has ? "Menüeintrag entfernen" : "Menüeintrag anlegen";
        DesktopEntryState.Text = has ? "vorhanden" : "";
    }

    void OnDesktopEntry(object? s, RoutedEventArgs e)
    {
        try
        {
            if (DesktopIntegration.HasDesktopEntry) DesktopIntegration.RemoveDesktopEntry();
            else DesktopIntegration.CreateDesktopEntry();
            UpdateDesktopEntry();
        }
        catch (Exception ex) { DesktopEntryState.Text = "Fehler: " + ex.Message; }
    }

    async void OnLogout(object? s, RoutedEventArgs e)
    {
        if (!await Dialogs.ConfirmAsync(this, "Abmelden",
                "Gespeichertes App-Passwort löschen?\n\nTipp: In Nextcloud unter Einstellungen → Sicherheit kann das App-Passwort zusätzlich widerrufen werden.",
                "Abmelden", "Abbrechen")) return;
        _vm.Pause();
        _cfg.AppPassword = "";
        Storage.SaveConfig(_cfg);
        _vm.SetConfig(_cfg);
        _vm.RemoteEntries.Clear();
        Close();
    }

    void OnSave(object? s, RoutedEventArgs e)
    {
        _cfg.MinimizeAction = MinTray.IsChecked == true ? "tray" : MinBackground.IsChecked == true ? "background" : "none";
        _cfg.MainLayout = LayoutStacked.IsChecked == true ? "stacked" : "side";
        _cfg.ShowStatusBar = StatusBarBox.IsChecked == true;
        // Über das ViewModel setzen: speichert und wirkt sofort (Standby-Sperre auch mitten im Upload)
        _vm.Overwrite = OverwriteBox.IsChecked == true;
        _vm.PreventSleep = PreventSleepBox.IsChecked == true;
        _cfg.CloseToTrayWhileUploading = CloseToTray.IsChecked == true;
        _cfg.NotifyWhenFinished = NotifyFinished.IsChecked == true;
        _cfg.ChunkSizeMb = (int)(ChunkSize.Value ?? 10);
        Storage.SaveConfig(_cfg);
        Close();
    }

    void OnCancel(object? s, RoutedEventArgs e) => Close();
}
