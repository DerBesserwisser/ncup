using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;

namespace NcupGui;

public partial class MainWindow : Window
{
    readonly MainViewModel _vm;
    bool _quitting;

    public MainWindow() : this(new MainViewModel()) { } // für den Designer

    public MainWindow(MainViewModel vm)
    {
        _vm = vm;
        DataContext = vm;
        InitializeComponent();

        AddHandler(DragDrop.DragEnterEvent, OnDragEnter);
        AddHandler(DragDrop.DragOverEvent, OnDragEnter);
        AddHandler(DragDrop.DragLeaveEvent, (_, _) => DropHint.IsVisible = false);
        AddHandler(DragDrop.DropEvent, OnDrop);

        vm.Files.CollectionChanged += (_, _) => EmptyHint.IsVisible = vm.Files.Count == 0;
        EmptyHint.IsVisible = vm.Files.Count == 0;
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MainViewModel.IsLoggedIn)) UpdateLoginButton();
        };
        UpdateLoginButton();
        UpdateHideButtons();
        ApplyLayout();
        Splitter.DragCompleted += (_, _) => SaveSplit();
        App.Current.TrayAvailabilityChanged += UpdateHideButtons;

        Opened += async (_, _) =>
        {
            if (IsStacked) EnsureHeightForStacked();
            if (!_vm.IsLoggedIn) await ShowLoginAsync();
            else await _vm.LoadFolderAsync(_vm.CurrentFolder);
        };
    }

    void UpdateLoginButton() => LoginButton.Content = _vm.IsLoggedIn ? "Konto wechseln …" : "Anmelden …";

    void UpdateHideButtons()
    {
        var app = App.Current;
        TrayButton.IsVisible = app.TrayAvailable;
        // GNOME-Alternative: immer anbieten, wenn Benachrichtigungen gehen und es kein Tray gibt,
        // unter GNOME zusätzlich auch dann, wenn ein Tray (AppIndicator-Erweiterung) vorhanden ist.
        BackgroundButton.IsVisible = app.BackgroundModeAvailable && (!app.TrayAvailable || DesktopIntegration.IsGnome);
    }

    // ------------------------------------------------------------ Fensterverhalten

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == WindowStateProperty && WindowState == WindowState.Minimized)
        {
            var action = _vm.Config?.MinimizeAction ?? "tray";
            if (action == "tray" && App.Current.TrayAvailable) App.Current.HideMainWindow(HideMode.Tray);
            else if (action == "background" && App.Current.BackgroundModeAvailable) App.Current.HideMainWindow(HideMode.Background);
        }
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        if (_quitting) { base.OnClosing(e); return; }
        e.Cancel = true;

        var app = App.Current;
        if (_vm.IsUploading && (_vm.Config?.CloseToTrayWhileUploading ?? true)
            && (app.TrayAvailable || app.BackgroundModeAvailable))
        {
            app.HideMainWindow(app.TrayAvailable ? HideMode.Tray : HideMode.Background);
            return;
        }
        _ = RequestQuitAsync();
    }

    public async Task RequestQuitAsync()
    {
        SaveSplit();
        if (_vm.IsUploading)
        {
            if (App.Current.IsHidden) App.Current.ShowMainWindow();
            var ok = await Dialogs.ConfirmAsync(this, "Upload läuft",
                "Es wird gerade hochgeladen. Pausieren und beenden?\n\nDer Upload kann beim nächsten Start an derselben Stelle fortgesetzt werden.",
                "Pausieren und beenden", "Weiter hochladen");
            if (!ok) return;
        }
        _quitting = true;
        await App.Current.QuitAsync();
    }

    void OnHideTray(object? s, RoutedEventArgs e) => App.Current.HideMainWindow(HideMode.Tray);
    void OnHideBackground(object? s, RoutedEventArgs e) => App.Current.HideMainWindow(HideMode.Background);

    // ------------------------------------------------------------ Anmeldung / Einstellungen

    async void OnLogin(object? s, RoutedEventArgs e) => await ShowLoginAsync();

    async Task ShowLoginAsync()
    {
        var dlg = new LoginWindow(_vm.Config);
        var cfg = await dlg.ShowDialog<NextcloudUploader.AppConfig?>(this);
        if (cfg == null) return;
        _vm.SetConfig(cfg);
        await _vm.LoadFolderAsync(cfg.LastRemoteFolder);
    }

    async void OnSettings(object? s, RoutedEventArgs e)
    {
        await new SettingsWindow(_vm).ShowDialog(this);
        await App.Current.InitTrayAsync();
    }

    // ------------------------------------------------------------ Zielordner

    async void OnFolderUp(object? s, RoutedEventArgs e) => await _vm.GoUpAsync();
    async void OnFolderRefresh(object? s, RoutedEventArgs e) => await _vm.RefreshFolderAsync();

    async void OnNewFolder(object? s, RoutedEventArgs e)
    {
        var name = await Dialogs.PromptAsync(this, "Neuer Ordner", $"Name des neuen Ordners in {_vm.CurrentFolder}:");
        if (!string.IsNullOrWhiteSpace(name)) await _vm.CreateFolderAsync(name.Trim());
    }

    async void OnFolderDoubleTapped(object? s, TappedEventArgs e) => await OpenSelectedFolder();

    async void OnFolderKeyDown(object? s, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) await OpenSelectedFolder();
        else if (e.Key == Key.Back) await _vm.GoUpAsync();
    }

    async Task OpenSelectedFolder()
    {
        if (FolderList.SelectedItem is RemoteEntry { IsFolder: true } f) await _vm.OpenSubfolderAsync(f.Name);
    }

    async void OnPathKeyDown(object? s, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && PathBox.Text is { } p) await _vm.LoadFolderAsync(p);
    }

    // ------------------------------------------------------------ Dateien

    async void OnAddFiles(object? s, RoutedEventArgs e)
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Dateien zum Hochladen auswählen",
            AllowMultiple = true,
        });
        _vm.AddPaths(files.Select(f => f.TryGetLocalPath()).OfType<string>());
    }

    async void OnAddFolder(object? s, RoutedEventArgs e)
    {
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "Ordner zum Hochladen auswählen (mit Unterordnern)",
            AllowMultiple = true,
        });
        _vm.AddPaths(folders.Select(f => f.TryGetLocalPath()).OfType<string>());
    }

    void OnRemoveSelected(object? s, RoutedEventArgs e) =>
        _vm.Remove(FileList.SelectedItems?.OfType<FileItem>().ToList() ?? []);

    void OnRemoveFinished(object? s, RoutedEventArgs e) => _vm.RemoveFinished();

    /// <summary>✕-Knopf direkt in einer Zeile der Upload-Liste.</summary>
    void OnRemoveItem(object? s, RoutedEventArgs e)
    {
        if ((s as Control)?.DataContext is FileItem item) _vm.Remove([item]);
        e.Handled = true; // Zeile dabei nicht auswählen
    }

    // ------------------------------------------------------------ Anordnung (nebeneinander / übereinander)

    // Einfache Vektorsymbole: zwei Spalten bzw. zwei Zeilen
    static readonly Avalonia.Media.Geometry SideIcon = Avalonia.Media.Geometry.Parse("M2,3H10V21H2Z M14,3H22V21H14Z");
    static readonly Avalonia.Media.Geometry StackedIcon = Avalonia.Media.Geometry.Parse("M2,2H22V10H2Z M2,14H22V22H2Z");

    bool IsStacked => _vm.Config?.MainLayout == "stacked";

    void OnToggleLayout(object? s, RoutedEventArgs e)
    {
        SaveSplit();
        var cfg = _vm.Config;
        if (cfg == null) return;
        cfg.MainLayout = IsStacked ? "side" : "stacked";
        _vm.SaveConfig();
        ApplyLayout();
        if (IsStacked) EnsureHeightForStacked();
    }

    void ApplyLayout()
    {
        var cfg = _vm.Config ?? new NextcloudUploader.AppConfig();
        bool stacked = IsStacked;
        MainArea.RowDefinitions.Clear();
        MainArea.ColumnDefinitions.Clear();

        if (stacked)
        {
            var ratio = Math.Clamp(cfg.StackedFolderRatio, 0.15, 0.85);
            MainArea.RowDefinitions.Add(new RowDefinition(ratio, GridUnitType.Star) { MinHeight = 160 });
            MainArea.RowDefinitions.Add(new RowDefinition(12, GridUnitType.Pixel));
            MainArea.RowDefinitions.Add(new RowDefinition(1 - ratio, GridUnitType.Star) { MinHeight = 160 });
            Place(FolderCard, 0, 0); Place(Splitter, 1, 0); Place(SplitterGrip, 1, 0); Place(FilesCard, 2, 0);
            Splitter.ResizeDirection = GridResizeDirection.Rows;
            SplitterGrip.Width = 48; SplitterGrip.Height = 4;
            FolderHint.IsVisible = false; // Platz sparen
        }
        else
        {
            var width = Math.Clamp(cfg.SideFolderWidth, 220, 900);
            MainArea.ColumnDefinitions.Add(new ColumnDefinition(width, GridUnitType.Pixel) { MinWidth = 220 });
            MainArea.ColumnDefinitions.Add(new ColumnDefinition(12, GridUnitType.Pixel));
            MainArea.ColumnDefinitions.Add(new ColumnDefinition(1, GridUnitType.Star) { MinWidth = 600 });
            Place(FolderCard, 0, 0); Place(Splitter, 0, 1); Place(SplitterGrip, 0, 1); Place(FilesCard, 0, 2);
            Splitter.ResizeDirection = GridResizeDirection.Columns;
            SplitterGrip.Width = 4; SplitterGrip.Height = 48;
            FolderHint.IsVisible = true;
        }

        // Der Knopf zeigt die Anordnung, zu der er umschaltet
        LayoutIcon.Data = stacked ? SideIcon : StackedIcon;
        LayoutText.Text = stacked ? "Nebeneinander" : "Übereinander";
        ToolTip.SetTip(LayoutButton, stacked
            ? "Zielordner und Upload-Liste nebeneinander anzeigen"
            : "Zielordner und Upload-Liste übereinander anzeigen");

        static void Place(Control c, int row, int col)
        {
            Grid.SetRow(c, row);
            Grid.SetColumn(c, col);
        }
    }

    /// <summary>
    /// Übereinander braucht mehr Höhe: Fenster vergrößern, soweit der Bildschirm Platz hat,
    /// und dabei vollständig sichtbar halten.
    /// </summary>
    void EnsureHeightForStacked()
    {
        const double wanted = 880;
        if (WindowState != WindowState.Normal || Height >= wanted) return;
        var screen = Screens.ScreenFromWindow(this);
        if (screen == null) return;
        var area = screen.WorkingArea;
        var scaling = screen.Scaling;
        var maxHeight = area.Height / scaling - 40; // Platz für die Titelleiste
        var newHeight = Math.Min(wanted, maxHeight);
        if (newHeight <= Height) return;
        Height = newHeight;
        var bottom = Position.Y + (int)((newHeight + 40) * scaling);
        if (bottom > area.Bottom)
            Position = new PixelPoint(Position.X, Math.Max(area.Y, area.Bottom - (int)((newHeight + 40) * scaling)));
    }

    /// <summary>Aktuelle Splitter-Position in den Einstellungen merken.</summary>
    void SaveSplit()
    {
        var cfg = _vm.Config;
        if (cfg == null) return;
        if (IsStacked && MainArea.RowDefinitions.Count == 3)
        {
            double a = MainArea.RowDefinitions[0].ActualHeight, b = MainArea.RowDefinitions[2].ActualHeight;
            if (a + b > 0) cfg.StackedFolderRatio = Math.Round(a / (a + b), 3);
        }
        else if (!IsStacked && MainArea.ColumnDefinitions.Count == 3 && MainArea.ColumnDefinitions[0].ActualWidth > 0)
        {
            cfg.SideFolderWidth = Math.Round(MainArea.ColumnDefinitions[0].ActualWidth);
        }
        _vm.SaveConfig();
    }

    void OnFileListKeyDown(object? s, KeyEventArgs e)
    {
        if (e.Key == Key.Delete) OnRemoveSelected(s, e);
    }

    void OnDragEnter(object? s, DragEventArgs e)
    {
        var hasFiles = e.DataTransfer.Contains(DataFormat.File);
        e.DragEffects = hasFiles ? DragDropEffects.Copy : DragDropEffects.None;
        DropHint.IsVisible = hasFiles;
    }

    void OnDrop(object? s, DragEventArgs e)
    {
        DropHint.IsVisible = false;
        var items = e.DataTransfer.TryGetFiles();
        if (items != null) _vm.AddPaths(items.Select(f => f.TryGetLocalPath()).OfType<string>());
    }

    // ------------------------------------------------------------ Upload

    async void OnStart(object? s, RoutedEventArgs e) => await _vm.StartAsync();
    void OnPause(object? s, RoutedEventArgs e) => _vm.Pause();
}
