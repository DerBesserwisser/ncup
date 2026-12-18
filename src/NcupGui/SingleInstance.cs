using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;

namespace NcupGui;

/// <summary>
/// Sorgt dafür, dass nur ein Fenster läuft. Ein zweiter Programmstart (z.B. aus dem
/// Startmenü, per Drag &amp; Drop oder "Öffnen mit") schickt seine Dateien an die
/// laufende Instanz und holt deren Fenster wieder nach vorne – auch aus dem Tray
/// bzw. dem Hintergrund-Modus.
/// </summary>
static class SingleInstance
{
    static readonly string PipeName = "NextcloudUploader-" + Convert.ToHexString(
        SHA256.HashData(Encoding.UTF8.GetBytes(Environment.UserName + "|" + Environment.UserDomainName)))[..16];

    static Mutex? _mutex;
    static CancellationTokenSource? _cts;

    /// <summary>Wird aufgerufen, wenn eine weitere Instanz gestartet wurde (Argumente = Dateien).</summary>
    public static event Action<string[]>? Activated;

    public static bool TryBecomePrimary(string[] args)
    {
        _mutex = new Mutex(true, @"Local\" + PipeName, out bool created);
        if (created)
        {
            _cts = new CancellationTokenSource();
            _ = Task.Run(() => ServerLoop(_cts.Token));
            return true;
        }

        // Zweite Instanz → an die erste übergeben
        try
        {
            using var client = new NamedPipeClientStream(".", PipeName, PipeDirection.Out);
            client.Connect(3000);
            using var w = new StreamWriter(client, Encoding.UTF8);
            foreach (var a in args) w.WriteLine(Path.GetFullPath(a));
            w.WriteLine("\u0004");
            w.Flush();
            return false;
        }
        catch
        {
            // Erste Instanz antwortet nicht (hängt/abgestürzt) → trotzdem starten
            return true;
        }
    }

    static async Task ServerLoop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await using var server = new NamedPipeServerStream(PipeName, PipeDirection.In, 1,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await server.WaitForConnectionAsync(ct);
                using var r = new StreamReader(server, Encoding.UTF8);
                var files = new List<string>();
                while (await r.ReadLineAsync(ct) is { } line && line != "\u0004")
                    if (line.Length > 0) files.Add(line);
                Activated?.Invoke(files.ToArray());
            }
            catch (OperationCanceledException) { return; }
            catch { await Task.Delay(500, CancellationToken.None); }
        }
    }

    public static void Stop()
    {
        _cts?.Cancel();
        try { _mutex?.ReleaseMutex(); } catch { }
    }
}
