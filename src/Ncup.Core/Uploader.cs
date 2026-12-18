using System.Net;
using System.Net.Http.Headers;

namespace NextcloudUploader;

public sealed class UploadOptions
{
    public long ChunkSize { get; init; } = 10L * 1024 * 1024;
    public bool Overwrite { get; init; }
    public int MaxRetries { get; init; } = 10;
    public TimeSpan StallTimeout { get; init; } = TimeSpan.FromSeconds(90);
}

public enum UploadResult { Uploaded, AlreadyThere, SkippedExists }

/// <summary>
/// Lädt eine Datei per Nextcloud "Chunked Upload v2" hoch:
///   MKCOL  /remote.php/dav/uploads/{user}/{id}
///   PUT    /remote.php/dav/uploads/{user}/{id}/{1..10000}
///   MOVE   /remote.php/dav/uploads/{user}/{id}/.file  →  Zieldatei
/// Die Upload-ID wird lokal gespeichert; beim erneuten Start werden bereits
/// vorhandene Teile auf dem Server erkannt und übersprungen.
/// </summary>
public sealed class Uploader(NextcloudClient nc, AppConfig cfg, UploadOptions opt, IUploadReporter rep)
{
    const long MinChunk = 5L * 1024 * 1024;   // Nextcloud-Minimum (außer letzter Teil)
    const int MaxChunks = 10000;              // Nextcloud-Maximum

    public async Task<UploadResult> UploadFileAsync(FileInfo file, string remotePath, CancellationToken ct)
    {
        remotePath = NextcloudClient.NormalizeRemote(remotePath);
        var destUrl = nc.FilesUrl(remotePath);
        var size = file.Length;
        var mtime = new DateTimeOffset(file.LastWriteTimeUtc).ToUnixTimeSeconds();
        var key = Storage.StateKey(cfg, file, remotePath);
        var state = Storage.LoadState(key);

        // Existiert die Zieldatei schon?
        var existing = await Retry(() => nc.StatAsync(remotePath, ct), "Ziel prüfen", ct);
        if (existing != null)
        {
            if (existing.IsFolder)
                throw new NextcloudException($"Am Ziel '{remotePath}' existiert ein Ordner mit diesem Namen.");
            if (existing.Size == size && SameTime(existing.LastModified, mtime))
            {
                // z.B. wenn das Zusammenfügen beim letzten Mal geklappt hat, die Antwort aber verloren ging
                rep.Info("bereits vollständig auf dem Server – übersprungen");
                if (state != null) await CleanupAsync(key, state, ct);
                return UploadResult.AlreadyThere;
            }
            if (!opt.Overwrite)
            {
                rep.Warning($"existiert bereits ({Fmt.Bytes(existing.Size)}) – übersprungen (Überschreiben nicht aktiviert)");
                return UploadResult.SkippedExists;
            }
        }

        if (size <= opt.ChunkSize && state == null)
        {
            await SimplePutAsync(file, destUrl, mtime, ct);
            return UploadResult.Uploaded;
        }

        // ---------- Chunked Upload ----------
        long chunkSize = state?.ChunkSize ?? opt.ChunkSize;
        chunkSize = Math.Max(chunkSize, MinChunk);
        if ((size + chunkSize - 1) / chunkSize > MaxChunks) chunkSize = (size + MaxChunks - 1) / MaxChunks;
        int chunkCount = (int)Math.Max(1, (size + chunkSize - 1) / chunkSize);

        var done = new HashSet<int>();
        if (state != null)
        {
            var parts = await Retry(() => nc.PropfindAsync(nc.UploadsUrl(state.UploadId), 1, ct), "Upload-Stand abfragen", ct);
            if (parts == null)
            {
                rep.Info("angefangener Upload ist auf dem Server nicht mehr vorhanden – starte neu");
                Storage.DeleteState(key);
                state = null;
            }
            else
            {
                foreach (var p in parts.Skip(1))
                    if (int.TryParse(p.Name, out var n) && n >= 1 && n <= chunkCount && p.Size == ChunkLen(n, chunkSize, size))
                        done.Add(n);
                rep.Info($"setze Upload fort: {done.Count}/{chunkCount} Teile bereits auf dem Server");
            }
        }

        if (state == null)
        {
            state = new UploadState
            {
                UploadId = "ncup-" + Guid.NewGuid().ToString("N"),
                ChunkSize = chunkSize,
                LocalPath = file.FullName,
                RemotePath = remotePath,
                FileSize = size,
                StartedUtc = DateTime.UtcNow,
            };
            await Retry(async () => { await nc.MkcolUploadAsync(state.UploadId, destUrl, ct); return true; },
                "Upload-Sitzung anlegen", ct);
            Storage.SaveState(key, state);
        }

        var commonHeaders = new Dictionary<string, string>
        {
            ["Destination"] = destUrl,
            ["OC-Total-Length"] = size.ToString(),
        };

        var progress = new ByteCounter(rep, size, done.Sum(n => ChunkLen(n, chunkSize, size)));
        await using (var fs = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.Read,
                         1024 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
        {
            for (int n = 1; n <= chunkCount; n++)
            {
                if (done.Contains(n)) continue;
                long offset = (n - 1) * chunkSize;
                long len = ChunkLen(n, chunkSize, size);
                await UploadChunkAsync(fs, offset, len, nc.UploadsUrl(state.UploadId) + "/" + n, commonHeaders, progress, ct);
            }
        }
        progress.Finish();

        // ---------- Zusammenfügen ----------
        rep.Info("Server fügt die Datei zusammen …");
        var moveHeaders = new Dictionary<string, string>
        {
            ["OC-Total-Length"] = size.ToString(),
            ["X-OC-Mtime"] = mtime.ToString(),
        };
        await AssembleAsync(state, destUrl, remotePath, size, mtime, moveHeaders, ct);
        rep.Info("fertig");
        Storage.DeleteState(key);
        return UploadResult.Uploaded;
    }

    static long ChunkLen(int n, long chunkSize, long total) =>
        Math.Min(chunkSize, total - (n - 1) * chunkSize);

    static bool SameTime(DateTimeOffset? lm, long unix) =>
        lm.HasValue && Math.Abs(lm.Value.ToUnixTimeSeconds() - unix) <= 2;

    async Task SimplePutAsync(FileInfo file, string destUrl, long mtime, CancellationToken ct)
    {
        var progress = new ByteCounter(rep, file.Length, 0);
        await using var fs = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.Read,
            1024 * 1024, FileOptions.Asynchronous);
        await UploadChunkAsync(fs, 0, file.Length, destUrl,
            new Dictionary<string, string> { ["X-OC-Mtime"] = mtime.ToString() }, progress, ct);
        progress.Finish();
    }

    async Task UploadChunkAsync(FileStream fs, long offset, long len, string url,
        Dictionary<string, string> headers, ByteCounter progress, CancellationToken ct)
    {
        for (int attempt = 1; ; attempt++)
        {
            using var stallCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var body = new ProgressStream(fs, offset, len, progress);
            var content = new StreamContent(body, 256 * 1024);
            content.Headers.ContentLength = len;
            content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");

            // Watchdog: wenn sich länger als StallTimeout nichts bewegt → abbrechen und erneut versuchen
            var watchdog = Task.Run(async () =>
            {
                try
                {
                    while (!stallCts.IsCancellationRequested)
                    {
                        await Task.Delay(2000, stallCts.Token);
                        if (DateTime.UtcNow - body.LastActivityUtc > opt.StallTimeout)
                        {
                            stallCts.Cancel();
                            return true;
                        }
                    }
                }
                catch (OperationCanceledException) { }
                return false;
            });

            try
            {
                await nc.PutAsync(url, content, headers, stallCts.Token);
                stallCts.Cancel();
                await watchdog;
                return;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && IsTransient(ex) && attempt < opt.MaxRetries)
            {
                stallCts.Cancel();
                bool stalled = await watchdog;
                progress.Rewind(body.BytesSent);
                var wait = Backoff(attempt);
                rep.Warning(stalled
                    ? $"Upload hängt seit {opt.StallTimeout.TotalSeconds:0}s – neuer Versuch {attempt + 1}/{opt.MaxRetries} in {wait.TotalSeconds:0}s"
                    : $"{Short(ex)} – neuer Versuch {attempt + 1}/{opt.MaxRetries} in {wait.TotalSeconds:0}s");
                await Task.Delay(wait, ct);
            }
            finally
            {
                content.Dispose();
            }
        }
    }

    async Task AssembleAsync(UploadState state, string destUrl, string remotePath, long size, long mtime,
        Dictionary<string, string> headers, CancellationToken ct)
    {
        var src = nc.UploadsUrl(state.UploadId) + "/.file";
        for (int attempt = 1; ; attempt++)
        {
            Exception? error = null;
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromMinutes(60));
                await nc.MoveAsync(src, destUrl, opt.Overwrite, headers, timeout.Token);
                return;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                error = ex;
            }

            // Bei großen Dateien läuft das Zusammenfügen auf dem Server oft weiter, auch wenn
            // ein Proxy/Gateway die Verbindung schon gekappt hat (z.B. HTTP 504). Daher nachsehen.
            rep.Warning($"Antwort beim Zusammenfügen: {Short(error)} – prüfe Ergebnis auf dem Server …");
            for (int i = 0; i < 60; i++)
            {
                var st = await Retry(() => nc.StatAsync(remotePath, ct), "Ziel prüfen", ct);
                if (st != null && !st.IsFolder && st.Size == size && SameTime(st.LastModified, mtime))
                    return;
                var upl = await Retry(() => nc.PropfindAsync(nc.UploadsUrl(state.UploadId), 0, ct), "Upload prüfen", ct);
                if (upl == null && st == null)
                    throw new NextcloudException("Upload-Sitzung verschwunden und Zieldatei nicht vorhanden. Bitte erneut starten.");
                if (upl != null && i >= 2) break; // Teile noch vorhanden → MOVE erneut versuchen
                await Task.Delay(TimeSpan.FromSeconds(10), ct);
            }

            if (!IsTransient(error) || attempt >= 5) throw error;
            await Task.Delay(Backoff(attempt), ct);
            rep.Info($"Zusammenfügen, Versuch {attempt + 1} …");
        }
    }

    async Task CleanupAsync(string key, UploadState state, CancellationToken ct)
    {
        try { await nc.DeleteAsync(nc.UploadsUrl(state.UploadId), ct); } catch { /* egal */ }
        Storage.DeleteState(key);
    }

    async Task<T> Retry<T>(Func<Task<T>> action, string what, CancellationToken ct)
    {
        for (int attempt = 1; ; attempt++)
        {
            try { return await action(); }
            catch (Exception ex) when (!ct.IsCancellationRequested && IsTransient(ex) && attempt < opt.MaxRetries)
            {
                var wait = Backoff(attempt);
                rep.Warning($"{what}: {Short(ex)} – neuer Versuch in {wait.TotalSeconds:0}s");
                await Task.Delay(wait, ct);
            }
        }
    }

    static TimeSpan Backoff(int attempt) => TimeSpan.FromSeconds(Math.Min(60, Math.Pow(2, attempt)));

    public static bool IsTransient(Exception ex) => ex switch
    {
        NextcloudException { Status: { } s } => (int)s >= 500 || s is HttpStatusCode.RequestTimeout
            or HttpStatusCode.TooManyRequests or HttpStatusCode.Locked or (HttpStatusCode)0,
        NextcloudException => false,
        HttpRequestException => true,
        IOException => true,
        OperationCanceledException => true, // Timeout/Watchdog (Benutzerabbruch wird vorher gefiltert)
        _ => false,
    } && ex is not NextcloudException { Status: HttpStatusCode.InsufficientStorage };

    static string Short(Exception ex) => ex switch
    {
        NextcloudException n => n.Message,
        OperationCanceledException => "Zeitüberschreitung",
        _ => (ex.InnerException?.Message ?? ex.Message).Split('\n')[0],
    };
}

/// <summary>Liest einen Ausschnitt einer Datei und meldet den Fortschritt.</summary>
sealed class ProgressStream(FileStream fs, long offset, long length, ByteCounter progress) : Stream
{
    long _pos;
    public long BytesSent => _pos;
    public DateTime LastActivityUtc { get; private set; } = DateTime.UtcNow;

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
    {
        var remaining = length - _pos;
        if (remaining <= 0) return 0;
        if (buffer.Length > remaining) buffer = buffer[..(int)remaining];
        fs.Position = offset + _pos;
        int n = await fs.ReadAsync(buffer, ct);
        _pos += n;
        LastActivityUtc = DateTime.UtcNow;
        progress.Add(n);
        return n;
    }

    public override Task<int> ReadAsync(byte[] b, int o, int c, CancellationToken ct) => ReadAsync(b.AsMemory(o, c), ct).AsTask();
    public override int Read(byte[] b, int o, int c) => ReadAsync(b.AsMemory(o, c)).AsTask().GetAwaiter().GetResult();
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => length;
    public override long Position { get => _pos; set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long o, SeekOrigin s) => throw new NotSupportedException();
    public override void SetLength(long v) => throw new NotSupportedException();
    public override void Write(byte[] b, int o, int c) => throw new NotSupportedException();
}

/// <summary>Rückmeldungen des Uploaders (Konsole oder GUI).</summary>
public interface IUploadReporter
{
    void Info(string message);
    void Warning(string message);
    /// <summary>Fortschritt der aktuellen Datei. Wird sehr häufig aufgerufen – selbst drosseln.</summary>
    void FileProgress(long done, long total);
}

sealed class ByteCounter
{
    readonly IUploadReporter _rep;
    readonly long _total;
    long _done;

    public ByteCounter(IUploadReporter rep, long total, long alreadyDone)
    {
        _rep = rep; _total = total; _done = alreadyDone;
        _rep.FileProgress(_done, _total);
    }

    public void Add(long n) => _rep.FileProgress(Interlocked.Add(ref _done, n), _total);
    public void Rewind(long n) => _rep.FileProgress(Interlocked.Add(ref _done, -n), _total);
    public void Finish() => _rep.FileProgress(_total, _total);
}

public static class Fmt
{
    public static string Bytes(long b)
    {
        string[] u = ["B", "KB", "MB", "GB", "TB"];
        double v = b; int i = 0;
        while (v >= 1024 && i < u.Length - 1) { v /= 1024; i++; }
        return i == 0 ? $"{b} B" : $"{v:0.0} {u[i]}";
    }

    public static string Duration(TimeSpan t) =>
        t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}" : $"{t.Minutes:00}:{t.Seconds:00}";
}
