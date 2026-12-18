using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Tmds.DBus.Protocol;

namespace NextcloudUploader;

/// <summary>
/// Verhindert, dass der Rechner in den Standby (Ruhezustand/Suspend) geht, solange das Objekt lebt.
/// Der Bildschirm darf sich weiterhin abschalten bzw. sperren.
///
/// Windows: SetThreadExecutionState(ES_SYSTEM_REQUIRED) auf einem eigenen Thread.
/// Linux:   systemd-logind "sleep"-Sperre (gilt für GNOME, KDE, XFCE, …) und zusätzlich unter GNOME
///          eine Sperre beim GNOME-Sitzungsmanager, damit GNOME gar nicht erst versucht einzuschlafen.
/// </summary>
public sealed class SleepInhibitor : IDisposable
{
    const string Who = "Nextcloud Uploader";

    readonly List<IDisposable> _locks;

    /// <summary>Welche Mechanismen aktiv sind (für die Anzeige), leer = keiner.</summary>
    public IReadOnlyList<string> Mechanisms { get; }
    public bool IsActive => Mechanisms.Count > 0;

    SleepInhibitor(List<IDisposable> locks, List<string> mechanisms)
    {
        _locks = locks;
        Mechanisms = mechanisms;
    }

    public static async Task<SleepInhibitor> AcquireAsync(string reason)
    {
        var locks = new List<IDisposable>();
        var names = new List<string>();

        if (OperatingSystem.IsWindows())
        {
            try
            {
                locks.Add(new WindowsLock());
                names.Add("Windows");
            }
            catch { /* ignorieren */ }
        }
        else if (OperatingSystem.IsLinux())
        {
            if (await TryLogindAsync(reason) is { } fd)
            {
                locks.Add(fd);
                names.Add("systemd-logind");
            }
            if (await TryGnomeSessionAsync(reason) is { } gnome)
            {
                locks.Add(gnome);
                names.Add("GNOME");
            }
        }
        return new SleepInhibitor(locks, names);
    }

    public void Dispose()
    {
        foreach (var l in _locks)
        {
            try { l.Dispose(); } catch { }
        }
        _locks.Clear();
    }

    // ------------------------------------------------------------------ Windows

    sealed class WindowsLock : IDisposable
    {
        const uint ES_CONTINUOUS = 0x80000000;
        const uint ES_SYSTEM_REQUIRED = 0x00000001;

        [DllImport("kernel32.dll")]
        static extern uint SetThreadExecutionState(uint esFlags);

        readonly ManualResetEventSlim _release = new();
        readonly Thread _thread;

        // Der Zustand gilt pro Thread. Deshalb ein eigener Thread, der so lange lebt wie die Sperre
        // (Threads aus dem Threadpool können jederzeit beendet oder wiederverwendet werden).
        public WindowsLock()
        {
            using var started = new ManualResetEventSlim();
            uint result = 0;
            _thread = new Thread(() =>
            {
                result = SetThreadExecutionState(ES_CONTINUOUS | ES_SYSTEM_REQUIRED);
                started.Set();
                _release.Wait();
                SetThreadExecutionState(ES_CONTINUOUS);
            })
            { IsBackground = true, Name = "Standby-Sperre" };
            _thread.Start();
            started.Wait();
            if (result == 0)
            {
                _release.Set();
                throw new InvalidOperationException("SetThreadExecutionState fehlgeschlagen");
            }
        }

        public void Dispose()
        {
            _release.Set();
            _thread.Join(2000);
        }
    }

    // ------------------------------------------------------------------ Linux: systemd-logind

    /// <summary>org.freedesktop.login1.Manager.Inhibit("sleep", …, "block") – die Sperre gilt, solange der Datei-Handle offen ist.</summary>
    static async Task<IDisposable?> TryLogindAsync(string reason)
    {
        var address = DBusAddress.System;
        if (string.IsNullOrEmpty(address)) return null;
        try
        {
            using var bus = new DBusConnection(address);
            await bus.ConnectAsync();
            MessageBuffer Msg()
            {
                using var w = bus.GetMessageWriter();
                w.WriteMethodCallHeader("org.freedesktop.login1", "/org/freedesktop/login1",
                    "org.freedesktop.login1.Manager", "Inhibit", "ssss");
                w.WriteString("sleep");
                w.WriteString(Who);
                w.WriteString(reason);
                w.WriteString("block");
                return w.CreateMessage();
            }
            var fd = await bus.CallMethodAsync(Msg(), (m, _) => m.GetBodyReader().ReadHandle<SafeFileHandle>(), null);
            return fd is { IsInvalid: false } ? fd : null;
        }
        catch { return null; }
    }

    // ------------------------------------------------------------------ Linux: GNOME-Sitzungsmanager

    /// <summary>GNOME hebt die Sperre auf, sobald unsere D-Bus-Verbindung endet.</summary>
    sealed class GnomeLock(DBusConnection bus) : IDisposable
    {
        public void Dispose() => bus.Dispose();
    }

    /// <summary>org.gnome.SessionManager.Inhibit mit Flag 4 (Suspend). Gilt, solange die Verbindung besteht.</summary>
    static async Task<IDisposable?> TryGnomeSessionAsync(string reason)
    {
        var address = DBusAddress.Session;
        if (string.IsNullOrEmpty(address)) return null;
        var bus = new DBusConnection(address);
        try
        {
            await bus.ConnectAsync();
            MessageBuffer Msg()
            {
                using var w = bus.GetMessageWriter();
                w.WriteMethodCallHeader("org.gnome.SessionManager", "/org/gnome/SessionManager",
                    "org.gnome.SessionManager", "Inhibit", "susu", MessageFlags.NoAutoStart);
                w.WriteString("nextcloud-uploader");
                w.WriteUInt32(0);   // kein Fenster-Bezug
                w.WriteString(reason);
                w.WriteUInt32(4);   // 4 = Suspend verhindern (Bildschirmsperre bleibt erlaubt)
                return w.CreateMessage();
            }
            await bus.CallMethodAsync(Msg(), (m, _) => m.GetBodyReader().ReadUInt32(), null);
            return new GnomeLock(bus);
        }
        catch
        {
            bus.Dispose();
            return null;
        }
    }
}
