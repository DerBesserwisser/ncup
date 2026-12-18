using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;

namespace NextcloudUploader;

public sealed record DavEntry(string Name, string Href, bool IsFolder, long Size, DateTimeOffset? LastModified);

public sealed class NextcloudException(string message, HttpStatusCode? status = null) : Exception(message)
{
    public HttpStatusCode? Status { get; } = status;
}

/// <summary>Schlanker WebDAV/OCS-Client für Nextcloud.</summary>
public sealed class NextcloudClient : IDisposable
{
    static readonly XNamespace D = "DAV:";
    static readonly HttpMethod Propfind = new("PROPFIND");
    static readonly HttpMethod Mkcol = new("MKCOL");
    static readonly HttpMethod Move = new("MOVE");

    readonly HttpClient _http;
    public string BaseUrl { get; }
    public string UserId { get; private set; }

    public NextcloudClient(string serverUrl, string loginName, string appPassword, string userId,
        bool allowInvalidCert)
    {
        BaseUrl = NormalizeServer(serverUrl);
        UserId = userId;
        _http = CreateHttp(allowInvalidCert);
        var token = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{loginName}:{appPassword}"));
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", token);
    }

    public static string NormalizeServer(string url)
    {
        url = url.Trim();
        if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            url = "https://" + url;
        url = url.TrimEnd('/');
        // Falls jemand die URL aus dem Browser kopiert
        foreach (var cut in new[] { "/index.php", "/remote.php", "/apps/" })
        {
            var i = url.IndexOf(cut, StringComparison.OrdinalIgnoreCase);
            if (i > 0) url = url[..i];
        }
        return url.TrimEnd('/');
    }

    public static HttpClient CreateHttp(bool allowInvalidCert)
    {
        var handler = new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            ConnectTimeout = TimeSpan.FromSeconds(30),
            KeepAlivePingDelay = TimeSpan.FromSeconds(30),
            KeepAlivePingTimeout = TimeSpan.FromSeconds(30),
        };
        if (allowInvalidCert)
            handler.SslOptions.RemoteCertificateValidationCallback = (_, _, _, _) => true;
        var http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("NextcloudUploader/1.0");
        http.DefaultRequestHeaders.Add("OCS-APIRequest", "true");
        return http;
    }

    // ---------- Pfade ----------

    public static string NormalizeRemote(string path)
    {
        var parts = path.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        var stack = new List<string>();
        foreach (var p in parts)
        {
            if (p == ".") continue;
            if (p == "..") { if (stack.Count > 0) stack.RemoveAt(stack.Count - 1); continue; }
            stack.Add(p);
        }
        return "/" + string.Join('/', stack);
    }

    static string Encode(string remotePath) =>
        string.Join('/', remotePath.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(Uri.EscapeDataString));

    public string FilesUrl(string remotePath) =>
        $"{BaseUrl}/remote.php/dav/files/{Uri.EscapeDataString(UserId)}/{Encode(remotePath)}";

    public string UploadsUrl(string uploadId) =>
        $"{BaseUrl}/remote.php/dav/uploads/{Uri.EscapeDataString(UserId)}/{Uri.EscapeDataString(uploadId)}";

    // ---------- Anmeldung per Browser (Nextcloud Login Flow v2) ----------

    /// <summary>
    /// Startet den Login Flow v2: <paramref name="showUrl"/> bekommt die Adresse, die im Browser
    /// geöffnet werden muss. Danach wird gewartet, bis der Benutzer den Zugriff erlaubt hat.
    /// </summary>
    public static async Task<LoginFlowResult> LoginFlowAsync(string server, bool insecure, Action<string> showUrl,
        CancellationToken ct)
    {
        server = NormalizeServer(server);
        using var http = CreateHttp(insecure);
        using var start = await http.PostAsync($"{server}/index.php/login/v2", null, ct);
        if (!start.IsSuccessStatusCode)
            throw new NextcloudException($"Login im Browser nicht verfügbar (HTTP {(int)start.StatusCode}). Bitte App-Passwort manuell eingeben.");
        var flow = JsonSerializer.Deserialize(await start.Content.ReadAsStringAsync(ct), JsonCtx.Default.LoginFlowStart)!;
        showUrl(flow.Login);

        var deadline = DateTime.UtcNow.AddMinutes(20);
        while (DateTime.UtcNow < deadline)
        {
            await Task.Delay(2000, ct);
            using var poll = await http.PostAsync(flow.Poll.Endpoint,
                new FormUrlEncodedContent([new("token", flow.Poll.Token)]), ct);
            if (poll.StatusCode == HttpStatusCode.NotFound) continue;
            if (!poll.IsSuccessStatusCode)
                throw new NextcloudException($"Login fehlgeschlagen (HTTP {(int)poll.StatusCode})");
            var r = JsonSerializer.Deserialize(await poll.Content.ReadAsStringAsync(ct), JsonCtx.Default.LoginFlowResult)!;
            r.Server = NormalizeServer(string.IsNullOrEmpty(r.Server) ? server : r.Server);
            return r;
        }
        throw new NextcloudException("Zeitüberschreitung beim Login.");
    }

    public static void OpenBrowser(string url)
    {
        try
        {
            if (OperatingSystem.IsWindows())
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true });
            else if (OperatingSystem.IsMacOS())
                System.Diagnostics.Process.Start("open", url);
            else
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("xdg-open", url)
                    { RedirectStandardError = true, RedirectStandardOutput = true });
        }
        catch { /* dann eben URL manuell öffnen */ }
    }

    /// <summary>Prüft Zugangsdaten, ermittelt die Benutzer-ID und speichert alles in der Konfiguration.</summary>
    public static async Task<(AppConfig cfg, string displayName)> VerifyAndSaveAsync(string server, string login,
        string password, bool insecure, CancellationToken ct)
    {
        server = NormalizeServer(server);
        using var nc = new NextcloudClient(server, login, password, login, insecure);
        var (id, name) = await nc.GetCurrentUserAsync(ct);
        var cfg = Storage.LoadConfig() ?? new AppConfig();
        cfg.ServerUrl = server;
        cfg.LoginName = login;
        cfg.UserId = id;
        cfg.AppPassword = password;
        cfg.AllowInvalidCertificate = insecure;
        Storage.SaveConfig(cfg);
        return (cfg, name);
    }

    public static NextcloudClient FromConfig(AppConfig c) =>
        new(c.ServerUrl, c.LoginName, c.AppPassword, c.UserId, c.AllowInvalidCertificate);

    // ---------- Benutzer ----------

    /// <summary>Prüft die Zugangsdaten und ermittelt die interne Benutzer-ID.</summary>
    public async Task<(string id, string displayName)> GetCurrentUserAsync(CancellationToken ct)
    {
        using var resp = await _http.GetAsync($"{BaseUrl}/ocs/v2.php/cloud/user?format=json", ct);
        if (resp.StatusCode == HttpStatusCode.Unauthorized)
            throw new NextcloudException("Anmeldung fehlgeschlagen (401). Benutzername/App-Passwort prüfen.", resp.StatusCode);
        await EnsureOk(resp, "Benutzerinfo abrufen");
        var json = await resp.Content.ReadAsStringAsync(ct);
        var root = JsonSerializer.Deserialize(json, JsonCtx.Default.JsonElement);
        var data = root.GetProperty("ocs").GetProperty("data");
        var id = data.GetProperty("id").GetString() ?? throw new NextcloudException("Keine Benutzer-ID erhalten");
        var dn = data.TryGetProperty("display-name", out var d) ? d.GetString() ?? id : id;
        UserId = id;
        return (id, dn);
    }

    // ---------- WebDAV ----------

    public async Task<List<DavEntry>?> PropfindAsync(string url, int depth, CancellationToken ct)
    {
        const string body = """
            <?xml version="1.0" encoding="utf-8"?>
            <d:propfind xmlns:d="DAV:">
              <d:prop><d:resourcetype/><d:getcontentlength/><d:getlastmodified/></d:prop>
            </d:propfind>
            """;
        using var req = new HttpRequestMessage(Propfind, url)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/xml")
        };
        req.Headers.Add("Depth", depth.ToString(CultureInfo.InvariantCulture));
        using var resp = await _http.SendAsync(req, ct);
        if (resp.StatusCode == HttpStatusCode.NotFound) return null;
        await EnsureOk(resp, "PROPFIND");
        var xml = XDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        var list = new List<DavEntry>();
        foreach (var r in xml.Descendants(D + "response"))
        {
            var href = r.Element(D + "href")?.Value ?? "";
            var prop = r.Elements(D + "propstat")
                .Where(ps => (ps.Element(D + "status")?.Value ?? "").Contains(" 200"))
                .Select(ps => ps.Element(D + "prop")).FirstOrDefault(p => p != null);
            var isFolder = prop?.Element(D + "resourcetype")?.Element(D + "collection") != null;
            long.TryParse(prop?.Element(D + "getcontentlength")?.Value, out var size);
            DateTimeOffset? lm = DateTimeOffset.TryParse(prop?.Element(D + "getlastmodified")?.Value,
                CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t) ? t : null;
            var name = Uri.UnescapeDataString(href.TrimEnd('/').Split('/').Last());
            list.Add(new DavEntry(name, href, isFolder, size, lm));
        }
        return list;
    }

    /// <summary>Liefert die Unterordner/Dateien eines Ordners (ohne den Ordner selbst), oder null wenn nicht vorhanden.</summary>
    public async Task<List<DavEntry>?> ListAsync(string remoteFolder, CancellationToken ct)
    {
        var all = await PropfindAsync(FilesUrl(remoteFolder), 1, ct);
        return all?.Skip(1).OrderBy(e => !e.IsFolder).ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public async Task<DavEntry?> StatAsync(string remotePath, CancellationToken ct)
    {
        var r = await PropfindAsync(FilesUrl(remotePath), 0, ct);
        return r?.FirstOrDefault();
    }

    public async Task CreateFolderRecursiveAsync(string remoteFolder, CancellationToken ct)
    {
        var parts = NormalizeRemote(remoteFolder).Split('/', StringSplitOptions.RemoveEmptyEntries);
        var current = "";
        foreach (var p in parts)
        {
            current += "/" + p;
            var st = await StatAsync(current, ct);
            if (st != null)
            {
                if (!st.IsFolder) throw new NextcloudException($"'{current}' existiert bereits als Datei.");
                continue;
            }
            using var resp = await _http.SendAsync(new HttpRequestMessage(Mkcol, FilesUrl(current)), ct);
            if (resp.StatusCode != HttpStatusCode.MethodNotAllowed) // 405 = existiert schon
                await EnsureOk(resp, $"Ordner '{current}' anlegen");
        }
    }

    public async Task MkcolUploadAsync(string uploadId, string destinationUrl, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(Mkcol, UploadsUrl(uploadId));
        req.Headers.Add("Destination", destinationUrl);
        using var resp = await _http.SendAsync(req, ct);
        if (resp.StatusCode != HttpStatusCode.MethodNotAllowed)
            await EnsureOk(resp, "Upload-Sitzung anlegen");
    }

    public async Task PutAsync(string url, HttpContent content, IDictionary<string, string> headers, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Put, url) { Content = content };
        foreach (var (k, v) in headers) req.Headers.TryAddWithoutValidation(k, v);
        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        await EnsureOk(resp, "PUT");
    }

    public async Task MoveAsync(string sourceUrl, string destinationUrl, bool overwrite,
        IDictionary<string, string> headers, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(Move, sourceUrl);
        req.Headers.Add("Destination", destinationUrl);
        req.Headers.Add("Overwrite", overwrite ? "T" : "F");
        foreach (var (k, v) in headers) req.Headers.TryAddWithoutValidation(k, v);
        using var resp = await _http.SendAsync(req, ct);
        await EnsureOk(resp, "Zusammenfügen (MOVE)");
    }

    public async Task DeleteAsync(string url, CancellationToken ct)
    {
        using var resp = await _http.SendAsync(new HttpRequestMessage(HttpMethod.Delete, url), ct);
        if (resp.StatusCode != HttpStatusCode.NotFound) await EnsureOk(resp, "DELETE");
    }

    static async Task EnsureOk(HttpResponseMessage resp, string what)
    {
        if (resp.IsSuccessStatusCode || (int)resp.StatusCode == 207) return;
        string detail = "";
        try
        {
            var body = await resp.Content.ReadAsStringAsync();
            var msg = XDocument.Parse(body).Descendants().FirstOrDefault(e => e.Name.LocalName == "message")?.Value;
            if (!string.IsNullOrWhiteSpace(msg)) detail = ": " + msg.Trim();
        }
        catch { /* kein XML */ }
        throw new NextcloudException($"{what} fehlgeschlagen – HTTP {(int)resp.StatusCode} {resp.ReasonPhrase}{detail}",
            resp.StatusCode);
    }

    public void Dispose() => _http.Dispose();
}
