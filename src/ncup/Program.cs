using System.Diagnostics;
using System.Net;
using System.Text;
using NextcloudUploader;

Console.OutputEncoding = Encoding.UTF8;

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    if (cts.IsCancellationRequested) return; // zweites Strg+C beendet sofort
    e.Cancel = true;
    cts.Cancel();
    Console.WriteLine("\nAbbruch … (Upload kann später mit demselben Befehl fortgesetzt werden)");
};

bool pauseAtEnd = false;
try
{
    if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
    {
        PrintHelp();
        return 0;
    }

    var cmd = args[0].ToLowerInvariant();
    var rest = args.Skip(1).ToList();

    // Dateien direkt übergeben (z.B. per Drag & Drop auf die .exe) → upload
    if (File.Exists(args[0]) || Directory.Exists(args[0]))
    {
        cmd = "upload";
        rest = args.ToList();
        pauseAtEnd = OperatingSystem.IsWindows();
    }

    return cmd switch
    {
        "login" => await Login(rest, cts.Token),
        "logout" => Logout(),
        "ls" or "list" => await List(rest, cts.Token),
        "upload" or "up" => await Upload(rest, cts.Token),
        "pending" => Pending(rest),
        _ => Fail($"Unbekannter Befehl '{args[0]}'. Hilfe: ncup --help"),
    };
}
catch (OperationCanceledException) when (cts.IsCancellationRequested)
{
    Console.WriteLine("Abgebrochen.");
    return 130;
}
catch (Exception ex) when (ex is NextcloudException or HttpRequestException or IOException or UnauthorizedAccessException)
{
    Console.ForegroundColor = ConsoleColor.Red;
    Console.Error.WriteLine("\nFehler: " + (ex is HttpRequestException h ? h.InnerException?.Message ?? h.Message : ex.Message));
    Console.ResetColor();
    return 1;
}
finally
{
    if (pauseAtEnd)
    {
        Console.WriteLine("\nEnter zum Schließen …");
        Console.ReadLine();
    }
}

// =====================================================================

static void PrintHelp()
{
    Console.WriteLine("""
        ncup – Nextcloud-Uploader mit Fortsetzen abgebrochener Uploads

        Verwendung:
          ncup login [server-url] [--manual] [--insecure]
                Anmelden. Standard: Anmeldung im Browser (Nextcloud Login Flow),
                dabei wird automatisch ein App-Passwort erzeugt.
                --manual    Benutzername und App-Passwort selbst eingeben
                --insecure  selbstsignierte Zertifikate akzeptieren

          ncup upload <datei|ordner>... [Optionen]
                Dateien hochladen. Ordner werden samt Unterordnern übertragen.
                -t, --to <ordner>      Zielordner in der Nextcloud (z.B. /Freunde/ISOs).
                                       Ohne Angabe: Ordner interaktiv auswählen.
                -o, --overwrite        vorhandene Dateien ersetzen (sonst überspringen)
                -c, --chunk-size <MB>  Größe der Teilstücke (Standard 10, min. 5)
                    --retries <n>      Wiederholungen pro Teilstück (Standard 10)
                    --stall <sek>      Teil neu senden, wenn sich so lange nichts tut (Standard 90)
                -w, --keep-awake       Standby verhindern, solange hochgeladen wird

          ncup ls [ordner]           Inhalt eines Nextcloud-Ordners anzeigen
          ncup pending [--clear]     angefangene Uploads anzeigen / vergessen
          ncup logout                gespeicherte Anmeldung löschen

        Ein abgebrochener Upload (Netzwerkfehler, Strg+C, Rechner aus …) wird fortgesetzt,
        indem man denselben Upload-Befehl einfach noch einmal ausführt. Nextcloud hebt
        angefangene Uploads in der Regel ca. 24 Stunden auf.

        Beispiele:
          ncup login https://cloud.example.org
          ncup upload ~/images/debian.iso --to /Freigaben/Images
          ncup upload "D:\Images\win11.img" "D:\Images\tools"
        """);
}

static int Fail(string msg)
{
    Console.Error.WriteLine(msg);
    return 2;
}

static string? Opt(List<string> a, params string[] names)
{
    for (int i = 0; i < a.Count; i++)
    {
        if (!names.Contains(a[i])) continue;
        if (i + 1 >= a.Count) throw new ArgumentException($"Option {a[i]} braucht einen Wert");
        var v = a[i + 1];
        a.RemoveRange(i, 2);
        return v;
    }
    return null;
}

static bool Flag(List<string> a, params string[] names) => a.RemoveAll(names.Contains) > 0;

static string Prompt(string label, string? def = null)
{
    Console.Write(def != null ? $"{label} [{def}]: " : $"{label}: ");
    var s = Console.ReadLine()?.Trim();
    if (s == null) throw new OperationCanceledException();
    return string.IsNullOrEmpty(s) ? def ?? "" : s;
}

static string ReadSecret(string label)
{
    Console.Write(label + ": ");
    if (Console.IsInputRedirected) return Console.ReadLine() ?? "";
    var sb = new StringBuilder();
    while (true)
    {
        var k = Console.ReadKey(intercept: true);
        if (k.Key == ConsoleKey.Enter) break;
        if (k.Key == ConsoleKey.Backspace) { if (sb.Length > 0) sb.Length--; continue; }
        if (!char.IsControl(k.KeyChar)) sb.Append(k.KeyChar);
    }
    Console.WriteLine();
    return sb.ToString();
}

static AppConfig RequireConfig()
{
    var cfg = Storage.LoadConfig();
    if (cfg == null || string.IsNullOrEmpty(cfg.AppPassword))
        throw new NextcloudException("Noch nicht angemeldet. Bitte zuerst:  ncup login <server-url>");
    return cfg;
}

static NextcloudClient Client(AppConfig c) => NextcloudClient.FromConfig(c);

// ---------------------------------------------------------------- login

static async Task<int> Login(List<string> a, CancellationToken ct)
{
    bool manual = Flag(a, "--manual", "-m");
    bool insecure = Flag(a, "--insecure", "-k");
    var old = Storage.LoadConfig();
    var server = a.FirstOrDefault() ?? Prompt("Nextcloud-Adresse", old?.ServerUrl);
    if (string.IsNullOrWhiteSpace(server)) return Fail("Keine Server-Adresse angegeben.");
    server = NextcloudClient.NormalizeServer(server);

    string login, password;
    if (manual)
    {
        Console.WriteLine("Tipp: App-Passwort erzeugen unter Einstellungen → Sicherheit → \"Neues App-Passwort erstellen\".");
        login = Prompt("Benutzername", old?.LoginName);
        password = ReadSecret("App-Passwort");
    }
    else
    {
        var r = await NextcloudClient.LoginFlowAsync(server, insecure, url =>
        {
            Console.WriteLine("Bitte im Browser anmelden und den Zugriff erlauben:");
            Console.WriteLine("  " + url);
            NextcloudClient.OpenBrowser(url);
            Console.WriteLine("Warte auf Bestätigung …");
        }, ct);
        (login, password, server) = (r.LoginName, r.AppPassword, r.Server);
    }

    var (cfg, name) = await NextcloudClient.VerifyAndSaveAsync(server, login, password, insecure, ct);
    var id = cfg.UserId;
    Console.WriteLine($"✓ Angemeldet als {name} ({id}) auf {server}");
    Console.WriteLine($"  Zugangsdaten gespeichert in {Storage.ConfigLocation}");
    return 0;
}

static int Logout()
{
    var cfg = Storage.LoadConfig();
    if (cfg == null) { Console.WriteLine("Nicht angemeldet."); return 0; }
    cfg.AppPassword = "";
    Storage.SaveConfig(cfg);
    Console.WriteLine("Zugangsdaten gelöscht. (Das App-Passwort kann in Nextcloud unter Einstellungen → Sicherheit widerrufen werden.)");
    return 0;
}

// ---------------------------------------------------------------- ls

static async Task<int> List(List<string> a, CancellationToken ct)
{
    var cfg = RequireConfig();
    using var nc = Client(cfg);
    var folder = NextcloudClient.NormalizeRemote(a.FirstOrDefault() ?? "/");
    var entries = await nc.ListAsync(folder, ct) ?? throw new NextcloudException($"Ordner '{folder}' nicht gefunden.");
    Console.WriteLine(folder);
    foreach (var e in entries)
        Console.WriteLine(e.IsFolder ? $"  📁 {e.Name}/" : $"     {e.Name,-50} {Fmt.Bytes(e.Size),10}");
    return 0;
}

// ---------------------------------------------------------------- pending

static int Pending(List<string> a)
{
    if (Flag(a, "--clear"))
    {
        Storage.ClearStates();
        Console.WriteLine("Liste angefangener Uploads geleert.");
        return 0;
    }
    var any = false;
    foreach (var s in Storage.AllStates())
    {
        any = true;
        Console.WriteLine($"  {s.LocalPath}\n    → {s.RemotePath}  ({Fmt.Bytes(s.FileSize)}, begonnen {s.StartedUtc.ToLocalTime():g})");
    }
    if (!any) Console.WriteLine("Keine angefangenen Uploads.");
    return 0;
}

// ---------------------------------------------------------------- upload

static async Task<int> Upload(List<string> a, CancellationToken ct)
{
    var cfg = RequireConfig();
    var target = Opt(a, "-t", "--to", "--target");
    var chunkMb = Opt(a, "-c", "--chunk-size");
    var retries = Opt(a, "--retries");
    var stall = Opt(a, "--stall");
    bool overwrite = Flag(a, "-o", "--overwrite");
    bool keepAwake = Flag(a, "-w", "--keep-awake");

    var unknown = a.FirstOrDefault(x => x.StartsWith('-') && !File.Exists(x) && !Directory.Exists(x));
    if (unknown != null) return Fail($"Unbekannte Option {unknown}");
    if (a.Count == 0) return Fail("Keine Dateien angegeben. Beispiel: ncup upload datei.iso --to /Images");

    // Lokale Dateien einsammeln: (Datei, relativer Zielpfad)
    var items = new List<(FileInfo file, string rel)>();
    foreach (var p in a)
    {
        var full = Path.GetFullPath(p);
        if (File.Exists(full))
            items.Add((new FileInfo(full), Path.GetFileName(full)));
        else if (Directory.Exists(full))
        {
            var dir = new DirectoryInfo(full);
            foreach (var f in dir.EnumerateFiles("*", SearchOption.AllDirectories).OrderBy(f => f.FullName))
                items.Add((f, dir.Name + "/" + Path.GetRelativePath(full, f.FullName).Replace('\\', '/')));
        }
        else return Fail($"Nicht gefunden: {p}");
    }

    using var nc = Client(cfg);
    if (string.IsNullOrEmpty(cfg.UserId)) await nc.GetCurrentUserAsync(ct);

    target = target != null
        ? NextcloudClient.NormalizeRemote(target)
        : await PickFolder(nc, cfg.LastRemoteFolder, ct);

    await nc.CreateFolderRecursiveAsync(target, ct);
    cfg.LastRemoteFolder = target;
    Storage.SaveConfig(cfg);

    var opt = new UploadOptions
    {
        ChunkSize = Math.Max(5, int.Parse(chunkMb ?? cfg.ChunkSizeMb.ToString())) * 1024L * 1024,
        Overwrite = overwrite,
        MaxRetries = retries != null ? Math.Max(1, int.Parse(retries)) : 10,
        StallTimeout = TimeSpan.FromSeconds(stall != null ? Math.Max(10, int.Parse(stall)) : 90),
    };
    var up = new Uploader(nc, cfg, opt, new ConsoleReporter());

    var total = items.Sum(i => i.file.Length);
    Console.WriteLine($"Ziel: {target}   ({items.Count} Datei(en), {Fmt.Bytes(total)})");
    using var sleepLock = keepAwake ? await SleepInhibitor.AcquireAsync("Upload in die Nextcloud läuft") : null;
    if (sleepLock != null)
        Console.WriteLine(sleepLock.IsActive
            ? $"Standby gesperrt ({string.Join(", ", sleepLock.Mechanisms)})"
            : "Hinweis: Standby-Sperre ist auf diesem System nicht möglich.");
    int ok = 0, skipped = 0, failed = 0;
    var createdDirs = new HashSet<string>();
    for (int i = 0; i < items.Count; i++)
    {
        var (file, rel) = items[i];
        var remote = NextcloudClient.NormalizeRemote(target + "/" + rel);
        Console.WriteLine($"\n[{i + 1}/{items.Count}] {rel}  ({Fmt.Bytes(file.Length)})");
        try
        {
            var parent = remote[..remote.LastIndexOf('/')];
            if (parent.Length > 0 && createdDirs.Add(parent)) await nc.CreateFolderRecursiveAsync(parent, ct);
            var r = await up.UploadFileAsync(file, remote, ct);
            if (r == UploadResult.Uploaded) ok++; else skipped++;
            Console.WriteLine();
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is NextcloudException or HttpRequestException or IOException or OperationCanceledException)
        {
            failed++;
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine($"\n  ✗ {ex.Message}");
            Console.ResetColor();
        }
    }

    Console.WriteLine($"\nFertig: {ok} hochgeladen, {skipped} übersprungen, {failed} fehlgeschlagen.");
    if (failed > 0) Console.WriteLine("Fehlgeschlagene Uploads werden beim erneuten Ausführen desselben Befehls fortgesetzt.");
    return failed > 0 ? 1 : 0;
}

static async Task<string> PickFolder(NextcloudClient nc, string start, CancellationToken ct)
{
    var current = NextcloudClient.NormalizeRemote(start);
    if (await nc.ListAsync(current, ct) == null) current = "/";
    while (true)
    {
        var folders = (await nc.ListAsync(current, ct) ?? []).Where(e => e.IsFolder).ToList();
        Console.WriteLine($"\nZielordner wählen – aktuell: {current}");
        for (int i = 0; i < folders.Count; i++) Console.WriteLine($"  {i + 1,3}) {folders[i].Name}/");
        Console.WriteLine("  Nummer = öffnen, '..' = hoch, '+Name' = neuer Unterordner, '/pfad' = direkt springen,");
        Console.WriteLine("  Enter = HIER hochladen");
        var s = Prompt(">");
        if (s == "") return current;
        if (s == "..") { current = NextcloudClient.NormalizeRemote(current + "/.."); continue; }
        if (s.StartsWith('+') && s.Length > 1)
        {
            var nf = NextcloudClient.NormalizeRemote(current + "/" + s[1..].Trim());
            await nc.CreateFolderRecursiveAsync(nf, ct);
            current = nf;
            continue;
        }
        if (s.StartsWith('/'))
        {
            var p = NextcloudClient.NormalizeRemote(s);
            if (await nc.ListAsync(p, ct) != null) current = p;
            else Console.WriteLine("  Ordner existiert nicht (mit '+Name' anlegen).");
            continue;
        }
        if (int.TryParse(s, out var n) && n >= 1 && n <= folders.Count)
        {
            current = NextcloudClient.NormalizeRemote(current + "/" + folders[n - 1].Name);
            continue;
        }
        Console.WriteLine("  Ungültige Eingabe.");
    }
}

sealed class ConsoleReporter : IUploadReporter
{
    readonly bool _interactive = !Console.IsOutputRedirected;
    readonly Stopwatch _sw = Stopwatch.StartNew();
    long _lastDraw = -100000, _startDone = -1, _total = -1;
    TimeSpan _start;
    bool _lineOpen;

    void EndLine() { if (_lineOpen) { Console.WriteLine(); _lineOpen = false; } }
    public void Info(string m) { EndLine(); Console.WriteLine("  " + m); }
    public void Warning(string m) { EndLine(); Console.WriteLine("  ⚠ " + m); }

    public void FileProgress(long done, long total)
    {
        if (total != _total || _startDone < 0 || done < _startDone) { _total = total; _startDone = done; _start = _sw.Elapsed; }
        var now = _sw.ElapsedMilliseconds;
        if (done != total && now - _lastDraw < (_interactive ? 250 : 10000)) return;
        _lastDraw = now;
        double pct = total == 0 ? 100 : done * 100.0 / total;
        double secs = Math.Max(0.001, (_sw.Elapsed - _start).TotalSeconds);
        double rate = (done - _startDone) / secs;
        string eta = rate > 1 && done < total ? Fmt.Duration(TimeSpan.FromSeconds((total - done) / rate)) : "--:--";
        const int width = 28;
        int filled = (int)Math.Round(pct / 100 * width);
        var line = $"  [{new string('█', filled)}{new string('░', width - filled)}] {pct,5:0.0}%  {Fmt.Bytes(done)}/{Fmt.Bytes(total)}  {Fmt.Bytes((long)rate)}/s  ETA {eta}";
        if (_interactive) { Console.Write("\r" + line.PadRight(100)); _lineOpen = true; }
        else Console.WriteLine(line);
        if (done == total) EndLine();
    }
}
