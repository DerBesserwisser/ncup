using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace NextcloudUploader;

public sealed class AppConfig
{
    public string ServerUrl { get; set; } = "";
    public string LoginName { get; set; } = "";
    /// <summary>Interne Benutzer-ID (kann vom Login-Namen abweichen, z.B. bei Login per E-Mail).</summary>
    public string UserId { get; set; } = "";
    public string AppPassword { get; set; } = "";
    public bool AllowInvalidCertificate { get; set; }
    public int ChunkSizeMb { get; set; } = 10;
    public string LastRemoteFolder { get; set; } = "/";

    // ---- Einstellungen der grafischen Oberfläche ----
    /// <summary>Was beim Minimieren passiert: "none", "tray" oder "background" (GNOME ohne Tray).</summary>
    public string MinimizeAction { get; set; } = "tray";
    /// <summary>Schließen-Knopf versteckt das Fenster nur, solange hochgeladen wird.</summary>
    public bool CloseToTrayWhileUploading { get; set; } = true;
    public bool OverwriteExisting { get; set; }
    public bool NotifyWhenFinished { get; set; } = true;
    /// <summary>Solange hochgeladen wird, darf der Rechner nicht in den Standby gehen.</summary>
    public bool PreventSleepWhileUploading { get; set; } = true;
    /// <summary>Anordnung im Hauptfenster: "side" (nebeneinander) oder "stacked" (übereinander).</summary>
    public string MainLayout { get; set; } = "side";
    /// <summary>Statuszeile am unteren Fensterrand anzeigen.</summary>
    public bool ShowStatusBar { get; set; } = true;
    /// <summary>Breite des Ordnerbereichs in Pixeln (nebeneinander).</summary>
    public double SideFolderWidth { get; set; } = 340;
    /// <summary>Anteil des Ordnerbereichs an der Höhe (übereinander), 0…1.</summary>
    public double StackedFolderRatio { get; set; } = 0.5;
}

/// <summary>Ein Eintrag der Upload-Warteschlange der GUI (wird zwischen Programmstarts gespeichert).</summary>
public sealed class QueueEntry
{
    public string LocalPath { get; set; } = "";
    /// <summary>Pfad relativ zum Zielordner, z.B. "Urlaub/bild1.jpg".</summary>
    public string RelativePath { get; set; } = "";
    /// <summary>Zielordner (wird beim Hinzufügen festgelegt; leer nur bei alten Einträgen).</summary>
    public string? TargetFolder { get; set; }
    /// <summary>Upload wurde schon begonnen (wird fortgesetzt). null = Eintrag aus älterer Version.</summary>
    public bool? Started { get; set; }
}

public sealed class UploadState
{
    public string UploadId { get; set; } = "";
    public long ChunkSize { get; set; }
    public string LocalPath { get; set; } = "";
    public string RemotePath { get; set; } = "";
    public long FileSize { get; set; }
    public DateTime StartedUtc { get; set; }
}

[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(AppConfig))]
[JsonSerializable(typeof(UploadState))]
[JsonSerializable(typeof(List<QueueEntry>))]
[JsonSerializable(typeof(LoginFlowStart))]
[JsonSerializable(typeof(LoginFlowResult))]
[JsonSerializable(typeof(JsonElement))]
internal partial class JsonCtx : JsonSerializerContext;

public sealed class LoginFlowStart
{
    [JsonPropertyName("poll")] public LoginFlowPoll Poll { get; set; } = new();
    [JsonPropertyName("login")] public string Login { get; set; } = "";
}

public sealed class LoginFlowPoll
{
    [JsonPropertyName("token")] public string Token { get; set; } = "";
    [JsonPropertyName("endpoint")] public string Endpoint { get; set; } = "";
}

public sealed class LoginFlowResult
{
    [JsonPropertyName("server")] public string Server { get; set; } = "";
    [JsonPropertyName("loginName")] public string LoginName { get; set; } = "";
    [JsonPropertyName("appPassword")] public string AppPassword { get; set; } = "";
}

public static class Storage
{
    public static string BaseDir
    {
        get
        {
            var dir = Environment.GetEnvironmentVariable("NCUP_HOME");
            if (string.IsNullOrEmpty(dir))
                dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData,
                    Environment.SpecialFolderOption.Create), "NextcloudUploader");
            Directory.CreateDirectory(dir);
            return dir;
        }
    }

    static string ConfigPath => Path.Combine(BaseDir, "config.json");
    static string StateDir => Directory.CreateDirectory(Path.Combine(BaseDir, "pending")).FullName;

    public static AppConfig? LoadConfig()
    {
        if (!File.Exists(ConfigPath)) return null;
        var cfg = JsonSerializer.Deserialize(File.ReadAllText(ConfigPath), JsonCtx.Default.AppConfig);
        if (cfg != null)
        {
            // Umgebungsvariablen haben Vorrang (z.B. für Skripte)
            var pw = Environment.GetEnvironmentVariable("NCUP_PASSWORD");
            if (!string.IsNullOrEmpty(pw)) cfg.AppPassword = pw;
        }
        return cfg;
    }

    public static void SaveConfig(AppConfig cfg)
    {
        WriteRestricted(ConfigPath, JsonSerializer.Serialize(cfg, JsonCtx.Default.AppConfig));
    }

    public static string ConfigLocation => ConfigPath;

    static void WriteRestricted(string path, string content)
    {
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, content);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(tmp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        File.Move(tmp, path, overwrite: true);
    }

    // ---- Warteschlange der GUI ----

    static string QueuePath => Path.Combine(BaseDir, "queue.json");

    public static List<QueueEntry> LoadQueue()
    {
        try
        {
            return File.Exists(QueuePath)
                ? JsonSerializer.Deserialize(File.ReadAllText(QueuePath), JsonCtx.Default.ListQueueEntry) ?? []
                : [];
        }
        catch { return []; }
    }

    public static void SaveQueue(List<QueueEntry> q) =>
        WriteRestricted(QueuePath, JsonSerializer.Serialize(q, JsonCtx.Default.ListQueueEntry));

    // ---- Zustand unterbrochener Uploads ----

    public static string StateKey(AppConfig cfg, FileInfo file, string remotePath)
    {
        var raw = string.Join('\n', cfg.ServerUrl, cfg.UserId, file.FullName, file.Length,
            file.LastWriteTimeUtc.Ticks, remotePath);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw)))[..32].ToLowerInvariant();
    }

    public static UploadState? LoadState(string key)
    {
        var p = Path.Combine(StateDir, key + ".json");
        if (!File.Exists(p)) return null;
        try { return JsonSerializer.Deserialize(File.ReadAllText(p), JsonCtx.Default.UploadState); }
        catch { return null; }
    }

    public static void SaveState(string key, UploadState state) =>
        WriteRestricted(Path.Combine(StateDir, key + ".json"), JsonSerializer.Serialize(state, JsonCtx.Default.UploadState));

    public static void DeleteState(string key)
    {
        var p = Path.Combine(StateDir, key + ".json");
        if (File.Exists(p)) File.Delete(p);
    }

    public static IEnumerable<UploadState> AllStates()
    {
        foreach (var f in Directory.EnumerateFiles(StateDir, "*.json"))
        {
            UploadState? s = null;
            try { s = JsonSerializer.Deserialize(File.ReadAllText(f), JsonCtx.Default.UploadState); } catch { }
            if (s != null) yield return s;
        }
    }

    public static void ClearStates()
    {
        foreach (var f in Directory.EnumerateFiles(StateDir, "*.json")) File.Delete(f);
    }
}
