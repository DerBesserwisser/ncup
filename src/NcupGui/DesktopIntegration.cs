using Avalonia.Platform;
using NextcloudUploader;
using Tmds.DBus.Protocol;

namespace NcupGui;

/// <summary>
/// Plattformspezifisches: Erkennung, ob ein Tray-Bereich vorhanden ist, Desktop-Benachrichtigungen
/// (freedesktop.org, z.B. GNOME/KDE) und Anlegen eines Startmenü-Eintrags unter Linux.
///
/// Hintergrund: Avalonia zeigt das Tray-Symbol unter Linux über das StatusNotifierItem-Protokoll an.
/// KDE, XFCE, Cinnamon, MATE und Ubuntu (mit vorinstallierter AppIndicator-Erweiterung) unterstützen
/// das. Ein "reines" GNOME (Fedora, Debian, Arch …) hat keinen Tray-Bereich. Dort bietet das Programm
/// stattdessen den Hintergrund-Modus an: Fenster ausblenden, Fortschritt per Benachrichtigung melden,
/// zurückholen per Klick auf die Benachrichtigung oder durch erneuten Programmstart.
/// </summary>
static class DesktopIntegration
{
    public static bool IsLinux => OperatingSystem.IsLinux();

    public static bool IsGnome =>
        IsLinux && (Environment.GetEnvironmentVariable("XDG_CURRENT_DESKTOP") ?? "")
            .Split(':').Any(d => d.Equals("GNOME", StringComparison.OrdinalIgnoreCase));

    /// <summary>Wird ausgelöst, wenn der Benutzer eine unserer Benachrichtigungen anklickt.</summary>
    public static event Action? NotificationClicked;

    static DBusConnection? _bus;
    static readonly HashSet<uint> OwnNotifications = [];
    static bool _signalWatched;

    static async Task<DBusConnection?> Bus()
    {
        if (!IsLinux) return null;
        if (_bus != null) return _bus;
        try
        {
            var addr = DBusAddress.Session;
            if (string.IsNullOrEmpty(addr)) return null;
            var c = new DBusConnection(addr);
            await c.ConnectAsync();
            _bus = c;
            return c;
        }
        catch { return null; }
    }

    /// <summary>Gibt es einen Tray-Bereich, in dem Avalonia sein Symbol anzeigen kann?</summary>
    public static async Task<bool> IsTrayAvailableAsync()
    {
        if (!IsLinux) return true; // Windows, macOS
        var bus = await Bus();
        if (bus == null) return false;
        try
        {
            MessageBuffer Msg()
            {
                using var w = bus.GetMessageWriter();
                w.WriteMethodCallHeader("org.freedesktop.DBus", "/org/freedesktop/DBus", "org.freedesktop.DBus",
                    "NameHasOwner", "s");
                w.WriteString("org.kde.StatusNotifierWatcher");
                return w.CreateMessage();
            }
            return await bus.CallMethodAsync(Msg(), (m, _) => m.GetBodyReader().ReadBool(), null);
        }
        catch { return false; }
    }

    public static bool NotificationsSupported => IsLinux;

    /// <summary>
    /// Zeigt eine Desktop-Benachrichtigung (nur Linux). Mit <paramref name="replacesId"/> wird eine
    /// vorhandene Benachrichtigung aktualisiert. Liefert die ID der Benachrichtigung.
    /// </summary>
    public static async Task<uint> NotifyAsync(string summary, string body, uint replacesId = 0, bool persistent = false)
    {
        var bus = await Bus();
        if (bus == null) return 0;
        try
        {
            await WatchActionsAsync(bus);
            var icon = IconPath();
            MessageBuffer Msg()
            {
                using var w = bus.GetMessageWriter();
                w.WriteMethodCallHeader("org.freedesktop.Notifications", "/org/freedesktop/Notifications",
                    "org.freedesktop.Notifications", "Notify", "susssasa{sv}i");
                w.WriteString("Nextcloud Uploader");
                w.WriteUInt32(replacesId);
                w.WriteString(icon);
                w.WriteString(summary);
                w.WriteString(body);
                var actions = w.WriteArrayStart(DBusType.String);
                w.WriteString("default");
                w.WriteString("Fenster öffnen");
                w.WriteArrayEnd(actions);
                var hints = w.WriteDictionaryStart();
                w.WriteDictionaryEntryStart();
                w.WriteString("desktop-entry");
                w.WriteVariantString(DesktopFileId);
                if (persistent)
                {
                    w.WriteDictionaryEntryStart();
                    w.WriteString("resident");
                    w.WriteVariantBool(true);
                }
                w.WriteDictionaryEnd(hints);
                w.WriteInt32(persistent ? 0 : -1); // 0 = bleibt stehen, -1 = Standard
                return w.CreateMessage();
            }
            var id = await bus.CallMethodAsync(Msg(), (m, _) => m.GetBodyReader().ReadUInt32(), null);
            lock (OwnNotifications) OwnNotifications.Add(id);
            return id;
        }
        catch { return 0; }
    }

    public static async Task CloseNotificationAsync(uint id)
    {
        if (id == 0) return;
        var bus = await Bus();
        if (bus == null) return;
        try
        {
            MessageBuffer Msg()
            {
                using var w = bus.GetMessageWriter();
                w.WriteMethodCallHeader("org.freedesktop.Notifications", "/org/freedesktop/Notifications",
                    "org.freedesktop.Notifications", "CloseNotification", "u");
                w.WriteUInt32(id);
                return w.CreateMessage();
            }
            await bus.CallMethodAsync(Msg());
        }
        catch { }
    }

    static async Task WatchActionsAsync(DBusConnection bus)
    {
        if (_signalWatched) return;
        _signalWatched = true;
        await bus.WatchSignalAsync(null, "/org/freedesktop/Notifications", "org.freedesktop.Notifications",
            "ActionInvoked",
            (m, _) => { var r = m.GetBodyReader(); return (r.ReadUInt32(), r.ReadString()); },
            (Notification<(uint id, string action)> n) =>
            {
                if (!n.HasValue) return;
                bool ours;
                lock (OwnNotifications) ours = OwnNotifications.Contains(n.Value.id);
                if (ours) NotificationClicked?.Invoke();
            }, ObserverFlags.None, emitOnCapturedContext: false);
    }

    // ---------------------------------------------------------------- Startmenü-Eintrag (Linux)

    const string DesktopFileId = "nextcloud-uploader";

    static string DataHome => Environment.GetEnvironmentVariable("XDG_DATA_HOME") is { Length: > 0 } d
        ? d
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share");

    static string DesktopFilePath => Path.Combine(DataHome, "applications", DesktopFileId + ".desktop");

    public static bool HasDesktopEntry => IsLinux && File.Exists(DesktopFilePath);

    /// <summary>Icon als Datei bereitstellen (für Benachrichtigungen und den .desktop-Eintrag).</summary>
    public static string IconPath()
    {
        var path = Path.Combine(Storage.BaseDir, "nextcloud-uploader.png");
        try
        {
            if (!File.Exists(path))
            {
                using var src = AssetLoader.Open(new Uri("avares://NextcloudUploader/Assets/app.png"));
                using var dst = File.Create(path);
                src.CopyTo(dst);
            }
        }
        catch { }
        return path;
    }

    /// <summary>
    /// Legt einen Eintrag im Anwendungsmenü an. Damit erscheint das Programm in der GNOME-Übersicht
    /// mit eigenem Symbol.
    /// </summary>
    public static string CreateDesktopEntry()
    {
        var exe = Environment.ProcessPath ?? throw new InvalidOperationException("Programmpfad unbekannt");
        var iconDir = Path.Combine(DataHome, "icons", "hicolor", "256x256", "apps");
        Directory.CreateDirectory(iconDir);
        File.Copy(IconPath(), Path.Combine(iconDir, DesktopFileId + ".png"), overwrite: true);
        Directory.CreateDirectory(Path.GetDirectoryName(DesktopFilePath)!);
        File.WriteAllText(DesktopFilePath, $"""
            [Desktop Entry]
            Type=Application
            Name=Nextcloud Uploader
            Comment=Dateien in die Nextcloud hochladen (mit Fortsetzen abgebrochener Uploads)
            Exec="{exe}" %F
            Icon={DesktopFileId}
            Terminal=false
            Categories=Network;FileTransfer;
            StartupWMClass=NextcloudUploader
            """);
        return DesktopFilePath;
    }

    public static void RemoveDesktopEntry()
    {
        if (File.Exists(DesktopFilePath)) File.Delete(DesktopFilePath);
    }
}
