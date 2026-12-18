using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Platform;
using Avalonia.Threading;

namespace NcupGui;

public enum HideMode { Tray, Background }

public partial class App : Application
{
    public static new App Current => (App)Application.Current!;

    MainViewModel _vm = null!;
    MainWindow _window = null!;
    IClassicDesktopStyleApplicationLifetime _lifetime = null!;
    TrayIcon? _tray;
    NativeMenuItem? _trayStartPause;
    WindowIcon? _iconIdle, _iconBusy;
    uint _backgroundNotification;
    DateTime _lastNotificationUpdate;

    /// <summary>Tray-Bereich verfügbar (Windows immer; Linux nur mit StatusNotifier-Unterstützung).</summary>
    public bool TrayAvailable { get; private set; }

    /// <summary>GNOME-Alternative zum Tray: Hintergrund-Modus mit Benachrichtigungen.</summary>
    public bool BackgroundModeAvailable => DesktopIntegration.NotificationsSupported;

    public bool IsHidden { get; private set; }

    public event Action? TrayAvailabilityChanged;

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            _lifetime = desktop;
            _vm = new MainViewModel();
            _vm.LoadQueue();
            if (desktop.Args is { Length: > 0 } args) _vm.AddPaths(args);

            _window = new MainWindow(_vm);
            desktop.MainWindow = _window;
            _window.Show();

            SingleInstance.Activated += files => Dispatcher.UIThread.Post(() =>
            {
                if (files.Length > 0) _vm.AddPaths(files);
                ShowMainWindow();
            });
            DesktopIntegration.NotificationClicked += () => Dispatcher.UIThread.Post(ShowMainWindow);

            _vm.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(MainViewModel.IsUploading)) UpdateTray();
            };
            _vm.FileFinished += item => _ = UpdateBackgroundNotification(force: false);
            _vm.UploadFinished += (ok, failed) => _ = OnUploadFinished(ok, failed);

            var tooltipTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            tooltipTimer.Tick += (_, _) => { if (_tray != null) _tray.ToolTipText = "Nextcloud Uploader – " + _vm.ShortStatus; };
            tooltipTimer.Start();

            _ = InitTrayAsync();
        }
        base.OnFrameworkInitializationCompleted();
    }

    // ------------------------------------------------------------------ Tray

    public async Task InitTrayAsync()
    {
        TrayAvailable = await DesktopIntegration.IsTrayAvailableAsync();
        if (TrayAvailable && _tray == null) CreateTray();
        TrayAvailabilityChanged?.Invoke();
    }

    void CreateTray()
    {
        _iconIdle = new WindowIcon(AssetLoader.Open(new Uri("avares://NextcloudUploader/Assets/tray.png")));
        _iconBusy = new WindowIcon(AssetLoader.Open(new Uri("avares://NextcloudUploader/Assets/tray-busy.png")));

        var show = new NativeMenuItem("Fenster anzeigen");
        show.Click += (_, _) => ShowMainWindow();
        _trayStartPause = new NativeMenuItem("Hochladen starten");
        _trayStartPause.Click += (_, _) =>
        {
            if (_vm.IsUploading) _vm.Pause();
            else _ = _vm.StartAsync();
        };
        var quit = new NativeMenuItem("Beenden");
        quit.Click += (_, _) => _ = _window.RequestQuitAsync();

        var menu = new NativeMenu();
        menu.Items.Add(show);
        menu.Items.Add(_trayStartPause);
        menu.Items.Add(new NativeMenuItemSeparator());
        menu.Items.Add(quit);

        _tray = new TrayIcon
        {
            Icon = _iconIdle,
            ToolTipText = "Nextcloud Uploader",
            Menu = menu,
            IsVisible = true,
        };
        _tray.Clicked += (_, _) =>
        {
            if (IsHidden) ShowMainWindow(); else HideMainWindow(HideMode.Tray);
        };
        TrayIcon.SetIcons(this, [_tray]);
        UpdateTray();
    }

    void UpdateTray()
    {
        if (_tray == null) return;
        _tray.Icon = _vm.IsUploading ? _iconBusy : _iconIdle;
        if (_trayStartPause != null)
            _trayStartPause.Header = _vm.IsUploading ? "Upload pausieren" : "Hochladen starten / fortsetzen";
    }

    // ------------------------------------------------------------------ Fenster aus-/einblenden

    public void HideMainWindow(HideMode mode)
    {
        if (mode == HideMode.Tray && !TrayAvailable) mode = HideMode.Background;
        if (mode == HideMode.Background && !BackgroundModeAvailable) return;

        _window.Hide();
        IsHidden = true;
        if (mode == HideMode.Background)
            _ = UpdateBackgroundNotification(force: true);
    }

    public void ShowMainWindow()
    {
        IsHidden = false;
        _window.Show();
        if (_window.WindowState == WindowState.Minimized) _window.WindowState = WindowState.Normal;
        _window.Activate();
        if (_backgroundNotification != 0)
        {
            _ = DesktopIntegration.CloseNotificationAsync(_backgroundNotification);
            _backgroundNotification = 0;
        }
    }

    /// <summary>GNOME-Hintergrund-Modus: eine dauerhafte Benachrichtigung zeigt den Stand an.</summary>
    async Task UpdateBackgroundNotification(bool force)
    {
        if (!IsHidden || (!force && _backgroundNotification == 0)) return;
        // Nicht zu oft aktualisieren – GNOME zeigt sonst jedes Mal ein Banner
        if (!force && DateTime.UtcNow - _lastNotificationUpdate < TimeSpan.FromSeconds(30)) return;
        _lastNotificationUpdate = DateTime.UtcNow;
        var body = _vm.IsUploading
            ? $"Upload läuft: {_vm.ShortStatus}\nKlicken, um das Fenster zu öffnen."
            : "Klicken, um das Fenster zu öffnen.";
        _backgroundNotification = await DesktopIntegration.NotifyAsync(
            "Nextcloud Uploader läuft im Hintergrund", body, _backgroundNotification, persistent: true);
    }

    async Task OnUploadFinished(int ok, int failed)
    {
        var hiddenOrMinimized = IsHidden || _window.WindowState == WindowState.Minimized || !_window.IsActive;
        if (_vm.Config?.NotifyWhenFinished == false || !hiddenOrMinimized) return;

        var summary = failed == 0 ? "Upload abgeschlossen" : "Upload mit Fehlern beendet";
        var body = failed == 0 ? $"{ok} Datei(en) hochgeladen." : $"{ok} ok, {failed} fehlgeschlagen.";
        if (DesktopIntegration.NotificationsSupported)
        {
            if (_backgroundNotification != 0)
            {
                await DesktopIntegration.CloseNotificationAsync(_backgroundNotification);
                _backgroundNotification = 0;
            }
            await DesktopIntegration.NotifyAsync(summary, body);
        }
        else if (_tray != null)
        {
            _tray.ToolTipText = $"Nextcloud Uploader – {summary}: {body}";
        }
    }

    public async Task QuitAsync()
    {
        _vm.Pause();
        _vm.SaveQueue();
        if (_tray != null) { _tray.IsVisible = false; _tray.Dispose(); }
        if (_backgroundNotification != 0)
            await Task.WhenAny(DesktopIntegration.CloseNotificationAsync(_backgroundNotification), Task.Delay(500));
        _lifetime.Shutdown();
    }
}
