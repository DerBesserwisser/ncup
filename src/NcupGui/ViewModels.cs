using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using Avalonia.Threading;
using NextcloudUploader;

namespace NcupGui;

public abstract class Observable : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        Raise(name!);
        return true;
    }

    protected void Raise(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public enum FileState { Waiting, Uploading, Done, Skipped, Paused, Error }

/// <summary>Eine Datei in der Warteschlange.</summary>
public sealed class FileItem : Observable
{
    public FileItem(string localPath, string relativePath, string? target)
    {
        LocalPath = localPath;
        RelativePath = relativePath;
        _target = target;
        Size = new FileInfo(localPath).Length;
    }

    public string LocalPath { get; }
    public string RelativePath { get; }
    public long Size { get; }
    public string SizeText => Fmt.Bytes(Size);

    string? _target;
    /// <summary>Zielordner (wird beim Start des Uploads festgelegt, danach bleibt er für das Fortsetzen fix).</summary>
    public string? Target { get => _target; set { if (Set(ref _target, value)) Raise(nameof(TargetText)); } }
    public string TargetText => _target == null
        ? "→ Ziel wird beim Start festgelegt"
        : "→ " + NextcloudClient.NormalizeRemote(_target + "/" + RelativePath);

    bool _started;
    /// <summary>Upload wurde begonnen – Ziel ist dann fest, damit das Fortsetzen funktioniert.</summary>
    public bool Started
    {
        get => _started;
        set { if (Set(ref _started, value)) Raise(nameof(CanChangeTarget)); }
    }

    /// <summary>Ziel darf nur geändert werden, solange noch nichts hochgeladen wurde.</summary>
    public bool CanChangeTarget => !_started && _state == FileState.Waiting;

    FileState _state;
    public FileState State
    {
        get => _state;
        set
        {
            if (!Set(ref _state, value)) return;
            Raise(nameof(StateText)); Raise(nameof(IsActive)); Raise(nameof(IsError)); Raise(nameof(IsFinished));
            Raise(nameof(CanChangeTarget));
            if (value is FileState.Done or FileState.Skipped) Done = Size;
        }
    }

    public bool IsActive => _state == FileState.Uploading;
    public bool IsError => _state == FileState.Error;
    public bool IsFinished => _state is FileState.Done or FileState.Skipped;

    public string StateText => _state switch
    {
        FileState.Waiting => "wartet",
        FileState.Uploading => "lädt hoch …",
        FileState.Done => "fertig ✓",
        FileState.Skipped => "übersprungen",
        FileState.Paused => "pausiert",
        FileState.Error => "Fehler",
        _ => "",
    };

    string _message = "";
    public string Message { get => _message; set => Set(ref _message, value); }

    long _done;
    /// <summary>Bereits übertragene Bytes (wird vom UI-Timer aktualisiert).</summary>
    public long Done
    {
        get => _done;
        set { if (Set(ref _done, Math.Clamp(value, 0, Size))) { Raise(nameof(Percent)); Raise(nameof(ProgressText)); } }
    }

    public double Percent => Size == 0 ? (IsFinished ? 100 : 0) : _done * 100.0 / Size;
    public string ProgressText => $"{Fmt.Bytes(_done)} / {Fmt.Bytes(Size)}";

    /// <summary>Vom Upload-Thread gesetzter Rohwert, den der UI-Timer übernimmt.</summary>
    internal long RawDone;

    public QueueEntry ToEntry() => new()
        { LocalPath = LocalPath, RelativePath = RelativePath, TargetFolder = Target, Started = Started };
}

public sealed class RemoteEntry(DavEntry e)
{
    public string Name { get; } = e.Name;
    public bool IsFolder { get; } = e.IsFolder;
    // Material-Design-Symbole (Ordner / Datei) als Vektorpfad – unabhängig von Emoji-Schriften
    static readonly Avalonia.Media.Geometry FolderIcon = Avalonia.Media.Geometry.Parse(
        "M10,4H4C2.89,4 2,4.89 2,6V18A2,2 0 0,0 4,20H20A2,2 0 0,0 22,18V8C22,6.89 21.1,6 20,6H12L10,4Z");
    static readonly Avalonia.Media.Geometry FileIcon = Avalonia.Media.Geometry.Parse(
        "M13,9V3.5L18.5,9M6,2C4.89,2 4,2.89 4,4V20A2,2 0 0,0 6,22H18A2,2 0 0,0 20,20V8L14,2H6Z");
    public Avalonia.Media.Geometry Icon => IsFolder ? FolderIcon : FileIcon;
    public string Info => IsFolder ? "" : Fmt.Bytes(e.Size);
    public double Opacity => IsFolder ? 1.0 : 0.55;
}

/// <summary>Zustand und Logik des Hauptfensters.</summary>
public sealed class MainViewModel : Observable
{
    public ObservableCollection<FileItem> Files { get; } = [];
    public ObservableCollection<RemoteEntry> RemoteEntries { get; } = [];

    public AppConfig? Config { get; private set; }

    readonly DispatcherTimer _timer;
    CancellationTokenSource? _cts;
    long _bytesSentThisRun;
    readonly Queue<(DateTime t, long bytes)> _speedSamples = new();

    /// <summary>Upload ist komplett durchgelaufen (ok, fehler).</summary>
    public event Action<int, int>? UploadFinished;
    /// <summary>Eine Datei ist fertig – für Benachrichtigungen im Hintergrund-Modus.</summary>
    public event Action<FileItem>? FileFinished;

    public MainViewModel()
    {
        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        _timer.Tick += (_, _) => RefreshProgress();
        Files.CollectionChanged += (_, _) => { RefreshProgress(); RaiseCanStart(); };
        // Auch ohne Anmeldung eine Konfiguration haben (z.B. für die Fensteranordnung)
        Config = Storage.LoadConfig() ?? new AppConfig();
        if (Config != null)
        {
            _overwrite = Config.OverwriteExisting;
            _preventSleep = Config.PreventSleepWhileUploading;
            _currentFolder = NextcloudClient.NormalizeRemote(Config.LastRemoteFolder);
        }
    }

    // ------------------------------------------------------------ Konto

    public bool IsLoggedIn => !string.IsNullOrEmpty(Config?.AppPassword);
    public string AccountText => IsLoggedIn ? $"{Config!.UserId} @ {Config.ServerUrl}" : "nicht angemeldet";

    public void SetConfig(AppConfig? cfg)
    {
        Config = cfg;
        Raise(nameof(IsLoggedIn)); Raise(nameof(AccountText)); RaiseCanStart();
    }

    public void SaveConfig()
    {
        if (Config != null) Storage.SaveConfig(Config);
    }

    NextcloudClient NewClient() => NextcloudClient.FromConfig(Config!);

    // ------------------------------------------------------------ Zielordner

    string _currentFolder = "/";
    public string CurrentFolder
    {
        get => _currentFolder;
        set
        {
            if (!Set(ref _currentFolder, NextcloudClient.NormalizeRemote(value))) return;
            if (Config != null) { Config.LastRemoteFolder = _currentFolder; SaveConfig(); }
        }
    }

    bool _isLoadingFolder;
    public bool IsLoadingFolder { get => _isLoadingFolder; set => Set(ref _isLoadingFolder, value); }

    string _folderError = "";
    public string FolderError { get => _folderError; set => Set(ref _folderError, value); }

    public async Task LoadFolderAsync(string folder)
    {
        if (!IsLoggedIn) return;
        IsLoadingFolder = true;
        FolderError = "";
        try
        {
            using var nc = NewClient();
            var list = await nc.ListAsync(folder, CancellationToken.None);
            if (list == null)
            {
                FolderError = $"Ordner '{folder}' gibt es nicht.";
                if (folder != "/") { await LoadFolderAsync("/"); }
                return;
            }
            CurrentFolder = folder;
            RemoteEntries.Clear();
            foreach (var e in list) RemoteEntries.Add(new RemoteEntry(e));
        }
        catch (Exception ex)
        {
            FolderError = "Ordner konnte nicht geladen werden: " + ErrorText(ex);
        }
        finally { IsLoadingFolder = false; }
    }

    public Task OpenSubfolderAsync(string name) => LoadFolderAsync(CurrentFolder + "/" + name);
    public Task GoUpAsync() => LoadFolderAsync(CurrentFolder + "/..");
    public Task RefreshFolderAsync() => LoadFolderAsync(CurrentFolder);

    public async Task CreateFolderAsync(string name)
    {
        var path = NextcloudClient.NormalizeRemote(CurrentFolder + "/" + name);
        try
        {
            using var nc = NewClient();
            await nc.CreateFolderRecursiveAsync(path, CancellationToken.None);
            await LoadFolderAsync(path);
        }
        catch (Exception ex) { FolderError = "Ordner anlegen fehlgeschlagen: " + ErrorText(ex); }
    }

    // ------------------------------------------------------------ Warteschlange

    public void AddPaths(IEnumerable<string> paths)
    {
        // Neue Dateien gehen in den gerade geöffneten Ordner. Dieselbe Datei darf in verschiedene Ordner.
        var target = CurrentFolder;
        var known = Files.Select(Key).ToHashSet();
        foreach (var p in paths)
        {
            try
            {
                var full = Path.GetFullPath(p);
                if (File.Exists(full))
                    Add(new FileItem(full, Path.GetFileName(full), target));
                else if (Directory.Exists(full))
                {
                    var dir = new DirectoryInfo(full);
                    foreach (var f in dir.EnumerateFiles("*", SearchOption.AllDirectories).OrderBy(f => f.FullName))
                        Add(new FileItem(f.FullName,
                            dir.Name + "/" + Path.GetRelativePath(full, f.FullName).Replace('\\', '/'), target));
                }
            }
            catch (Exception ex) { StatusMessage = $"Kann '{p}' nicht hinzufügen: {ex.Message}"; }
        }
        SaveQueue();

        void Add(FileItem item)
        {
            if (known.Add(Key(item))) Files.Add(item);
        }

        static string Key(FileItem f) =>
            f.LocalPath + "|" + NextcloudClient.NormalizeRemote(f.Target + "/" + f.RelativePath);
    }

    /// <summary>Noch nicht begonnenen Dateien einen anderen Zielordner geben.</summary>
    public void ChangeTarget(IEnumerable<FileItem> items, string folder)
    {
        int n = 0;
        foreach (var i in items.Where(i => i.CanChangeTarget).ToList()) { i.Target = folder; n++; }
        if (n > 0)
        {
            StatusMessage = $"{n} Datei(en) werden nach {folder} hochgeladen.";
            SaveQueue();
        }
    }

    public void Remove(IEnumerable<FileItem> items)
    {
        foreach (var i in items.Where(i => !i.IsActive).ToList()) Files.Remove(i);
        SaveQueue();
    }

    public void RemoveFinished()
    {
        foreach (var i in Files.Where(f => f.IsFinished).ToList()) Files.Remove(i);
        SaveQueue();
    }

    public void LoadQueue()
    {
        foreach (var e in Storage.LoadQueue())
        {
            if (!File.Exists(e.LocalPath)) continue;
            var item = new FileItem(e.LocalPath, e.RelativePath, e.TargetFolder);
            // Ältere Versionen haben das Ziel erst beim Start gesetzt: Ziel vorhanden = begonnen
            item.Started = e.Started ?? e.TargetFolder != null;
            if (item.Started) item.State = FileState.Paused; // wird fortgesetzt
            Files.Add(item);
        }
    }

    public void SaveQueue()
    {
        try { Storage.SaveQueue(Files.Where(f => !f.IsFinished).Select(f => f.ToEntry()).ToList()); }
        catch { /* nicht kritisch */ }
    }

    // ------------------------------------------------------------ Optionen

    bool _overwrite;
    public bool Overwrite
    {
        get => _overwrite;
        set { if (Set(ref _overwrite, value) && Config != null) { Config.OverwriteExisting = value; SaveConfig(); } }
    }

    bool _preventSleep = true;
    /// <summary>Optional: Standby verhindern, solange hochgeladen wird.</summary>
    public bool PreventSleep
    {
        get => _preventSleep;
        set
        {
            if (!Set(ref _preventSleep, value)) return;
            if (Config != null) { Config.PreventSleepWhileUploading = value; SaveConfig(); }
            _ = UpdateSleepLockAsync(); // wirkt auch mitten im Upload
        }
    }

    SleepInhibitor? _sleepLock;
    bool _sleepLockBusy;

    string _sleepStatus = "";
    /// <summary>Kurzinfo neben dem Häkchen, z.B. "aktiv (systemd-logind, GNOME)".</summary>
    public string SleepStatus { get => _sleepStatus; private set => Set(ref _sleepStatus, value); }

    async Task UpdateSleepLockAsync()
    {
        if (_sleepLockBusy) return;
        _sleepLockBusy = true;
        try
        {
            bool want = IsUploading && PreventSleep;
            if (want && _sleepLock == null)
            {
                _sleepLock = await SleepInhibitor.AcquireAsync("Upload in die Nextcloud läuft");
                SleepStatus = _sleepLock.IsActive
                    ? $"Standby gesperrt ({string.Join(", ", _sleepLock.Mechanisms)})"
                    : "Standby-Sperre nicht möglich";
            }
            else if (!want && _sleepLock != null)
            {
                _sleepLock.Dispose();
                _sleepLock = null;
                SleepStatus = "";
            }
        }
        finally { _sleepLockBusy = false; }
        // Falls sich der Wunsch geändert hat, während wir beschäftigt waren
        if ((IsUploading && PreventSleep) != (_sleepLock != null)) await UpdateSleepLockAsync();
    }

    // ------------------------------------------------------------ Fortschritt

    bool _isUploading;
    public bool IsUploading
    {
        get => _isUploading;
        private set { if (Set(ref _isUploading, value)) { RaiseCanStart(); Raise(nameof(StartButtonText)); } }
    }

    public bool CanStart => IsLoggedIn && !IsUploading && Files.Any(f => !f.IsFinished);
    public string StartButtonText => Files.Any(f => f.State is FileState.Paused or FileState.Error) ? "▶  Fortsetzen" : "▶  Hochladen";
    void RaiseCanStart() { Raise(nameof(CanStart)); Raise(nameof(StartButtonText)); }

    FileItem? _current;
    public FileItem? Current { get => _current; private set { if (Set(ref _current, value)) Raise(nameof(CurrentName)); } }
    public string CurrentName => _current == null ? "–" : _current.RelativePath;

    double _totalPercent;
    public double TotalPercent { get => _totalPercent; private set => Set(ref _totalPercent, value); }

    string _totalText = "";
    public string TotalText { get => _totalText; private set => Set(ref _totalText, value); }

    string _speedText = "";
    public string SpeedText { get => _speedText; private set => Set(ref _speedText, value); }

    string _statusMessage = "Bereit.";
    public string StatusMessage { get => _statusMessage; set => Set(ref _statusMessage, value); }

    /// <summary>Kurztext für Tray-Tooltip und Benachrichtigungen.</summary>
    public string ShortStatus => IsUploading
        ? $"{TotalPercent:0}% – {CountDone}/{Files.Count} Dateien{(SpeedText.Length > 0 ? " – " + SpeedText : "")}"
        : "bereit";

    int CountDone => Files.Count(f => f.IsFinished);

    public void RefreshProgress()
    {
        foreach (var f in Files)
            if (f.State is FileState.Uploading) f.Done = Interlocked.Read(ref f.RawDone);

        long total = Files.Sum(f => f.Size);
        long done = Files.Sum(f => f.Done);
        TotalPercent = total == 0 ? 0 : done * 100.0 / total;
        TotalText = Files.Count == 0
            ? "Keine Dateien ausgewählt"
            : $"{CountDone} von {Files.Count} Dateien  ·  {Fmt.Bytes(done)} von {Fmt.Bytes(total)}";

        if (IsUploading)
        {
            var now = DateTime.UtcNow;
            _speedSamples.Enqueue((now, Interlocked.Read(ref _bytesSentThisRun)));
            while (_speedSamples.Count > 2 && now - _speedSamples.Peek().t > TimeSpan.FromSeconds(8))
                _speedSamples.Dequeue();
            var (t0, b0) = _speedSamples.Peek();
            var secs = (now - t0).TotalSeconds;
            if (secs >= 1)
            {
                var rate = (Interlocked.Read(ref _bytesSentThisRun) - b0) / secs;
                var eta = rate > 1 ? " · noch " + Fmt.Duration(TimeSpan.FromSeconds((total - done) / rate)) : "";
                SpeedText = $"{Fmt.Bytes((long)rate)}/s{eta}";
            }
        }
        else SpeedText = "";
        Raise(nameof(ShortStatus));
    }

    // ------------------------------------------------------------ Upload

    public async Task StartAsync()
    {
        if (!CanStart || Config == null) return;
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        IsUploading = true;
        await UpdateSleepLockAsync();
        _bytesSentThisRun = 0;
        _speedSamples.Clear();
        _timer.Start();

        // Noch nicht begonnene Dateien bekommen den aktuell gewählten Zielordner.
        var target = CurrentFolder;
        foreach (var f in Files.Where(f => f.Target == null)) f.Target = target;
        foreach (var f in Files.Where(f => f.State is FileState.Error or FileState.Paused))
        {
            f.State = FileState.Waiting;
            f.Message = "";
        }
        SaveQueue();

        int ok = 0, failed = 0;
        var createdDirs = new HashSet<string>();
        try
        {
            using var nc = NewClient();
            var opt = new UploadOptions
            {
                ChunkSize = Math.Max(5, Config.ChunkSizeMb) * 1024L * 1024,
                Overwrite = Overwrite,
            };

            while (!ct.IsCancellationRequested)
            {
                var item = Files.FirstOrDefault(f => f.State == FileState.Waiting);
                if (item == null) break;

                Current = item;
                item.State = FileState.Uploading;
                item.Started = true;
                SaveQueue();
                item.RawDone = 0;
                item.Done = 0;
                StatusMessage = $"Lade hoch: {item.RelativePath}";
                var remote = NextcloudClient.NormalizeRemote(item.Target + "/" + item.RelativePath);
                var reporter = new GuiReporter(this, item);
                try
                {
                    var file = new FileInfo(item.LocalPath);
                    if (!file.Exists) throw new FileNotFoundException("Lokale Datei nicht mehr vorhanden");
                    var parent = remote[..remote.LastIndexOf('/')];
                    if (parent.Length > 0 && createdDirs.Add(parent))
                        await Task.Run(() => nc.CreateFolderRecursiveAsync(parent, ct), ct);

                    var result = await Task.Run(() => new Uploader(nc, Config, opt, reporter).UploadFileAsync(file, remote, ct), ct);
                    item.State = result == UploadResult.SkippedExists ? FileState.Skipped : FileState.Done;
                    if (result == UploadResult.Uploaded) item.Message = "";
                    ok++;
                    SaveQueue();
                    FileFinished?.Invoke(item);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    item.State = FileState.Paused;
                    item.Message = "pausiert – wird beim nächsten Start fortgesetzt";
                }
                catch (Exception ex)
                {
                    item.State = FileState.Error;
                    item.Message = ErrorText(ex);
                    failed++;
                }
                if (!item.IsFinished) item.Done = Interlocked.Read(ref item.RawDone);
            }
        }
        finally
        {
            _timer.Stop();
            Current = null;
            IsUploading = false;
            await UpdateSleepLockAsync();
            RefreshProgress();
            SaveQueue();
        }

        if (ct.IsCancellationRequested)
            StatusMessage = "Pausiert. Mit „Fortsetzen“ geht es an derselben Stelle weiter.";
        else
        {
            StatusMessage = failed == 0
                ? $"Fertig: {ok} Datei(en) hochgeladen bzw. bereits vorhanden."
                : $"Fertig mit Fehlern: {ok} ok, {failed} fehlgeschlagen. „Fortsetzen“ versucht es erneut.";
            UploadFinished?.Invoke(ok, failed);
        }
        _ = RefreshFolderAsync(); // neu hochgeladene Dateien im Zielordner anzeigen
    }

    public void Pause() => _cts?.Cancel();

    internal void AddSent(long n) => Interlocked.Add(ref _bytesSentThisRun, n);

    public static string ErrorText(Exception ex) => ex switch
    {
        HttpRequestException h => h.InnerException?.Message ?? h.Message,
        OperationCanceledException => "Zeitüberschreitung",
        _ => ex.Message,
    };

    /// <summary>Verbindet den Uploader (läuft im Hintergrund-Thread) mit der Oberfläche.</summary>
    sealed class GuiReporter(MainViewModel vm, FileItem item) : IUploadReporter
    {
        long _last = -1;

        public void Info(string message) => Post(message);
        public void Warning(string message) => Post("⚠ " + message);

        void Post(string msg) => Dispatcher.UIThread.Post(() =>
        {
            item.Message = msg;
            vm.StatusMessage = $"{item.RelativePath}: {msg}";
        });

        public void FileProgress(long done, long total)
        {
            // Erster Wert = Stand beim Fortsetzen; zählt nicht zur Geschwindigkeit
            var last = Interlocked.Exchange(ref _last, done);
            if (last >= 0 && done > last) vm.AddSent(done - last);
            Interlocked.Exchange(ref item.RawDone, done);
        }
    }
}
