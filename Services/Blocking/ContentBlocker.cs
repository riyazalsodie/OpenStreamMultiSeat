using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace OpenStreamMS.Services.Blocking;

/// <summary>Dónde se aplican las reglas de bloqueo.</summary>
public static class BlockScopes
{
    /// <summary>Solo en los puestos (sesiones de Windows que no son la consola). La consola no se toca.</summary>
    public const string Seats = "seats";
    /// <summary>En todo el equipo: consola y puestos (hosts + aviso para todos).</summary>
    public const string All = "all";

    public static string Normalize(string? value) =>
        string.Equals(value?.Trim(), All, StringComparison.OrdinalIgnoreCase) ? All : Seats;
}

/// <summary>Estado persistido del control de contenido (webs bloqueadas y apps bloqueadas).</summary>
public sealed record BlockState(
    bool SitesEnabled = true,
    string Scope = BlockScopes.Seats,
    List<string>? Domains = null,
    List<string>? Apps = null)
{
    [JsonIgnore] public List<string> DomainList => Domains ?? [];
    [JsonIgnore] public List<string> AppList => Apps ?? [];
}

/// <summary>Lo que ve el panel en GET /api/block/status.</summary>
public sealed record BlockStatus(
    bool SitesEnabled,
    string Scope,
    List<string> Domains,
    List<string> Apps,
    List<string> SeatUsers,
    string HostsPath,
    string BlockerPath,
    string PacUrl);

/// <summary>
/// Control de contenido del equipo:
///  - Webs: en modo "all" usa la sección gestionada del fichero hosts (todo el equipo). En modo
///    "seats" usa un PAC por usuario (AutoConfigURL en el HKCU de las cuentas de los puestos) que
///    manda los dominios bloqueados a un proxy local que responde 403; la consola no se entera.
///  - Apps: Image File Execution Options apunta a OsmsBlock.exe. El aviso decide por sesión:
///    en modo "all" bloquea siempre; en modo "seats" solo bloquea si la sesión no es la consola
///    y, si no, arranca el programa real. El servicio además cierra procesos ya abiertos en las
///    sesiones que tocan.
/// </summary>
public static class ContentBlocker
{
    private const string StartMarker = "# >>> OpenStreamMS site blocklist (managed) >>>";
    private const string EndMarker   = "# <<< OpenStreamMS site blocklist (managed) <<<";
    private const string IfeoBase    = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Image File Execution Options";
    private const string StubResourceName = "OpenStreamMS.OsmsBlock.exe";
    private const int BlockProxyPort = 49555;
    private const int BlockProxyPortTries = 20;
    private const uint WTS_CURRENT_SERVER = 0;
    private const uint WTS_ACTIVE_CONSOLE = 0xFFFFFFFF;

    private static readonly object Gate = new();
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
    };

    // Procesos del sistema que nunca se deben bloquear (romperían Windows).
    private static readonly HashSet<string> ProtectedApps = new(StringComparer.OrdinalIgnoreCase)
    {
        "smss.exe", "csrss.exe", "wininit.exe", "services.exe", "lsass.exe", "winlogon.exe",
        "svchost.exe", "dwm.exe", "explorer.exe", "taskhostw.exe", "sihost.exe", "fontdrvhost.exe",
        "ctfmon.exe", "conhost.exe", "runtimebroker.exe", "searchhost.exe", "startmenuexperiencehost.exe",
        "shellexperiencehost.exe", "applicationframehost.exe", "systemsettings.exe", "lockapp.exe",
        "logonui.exe", "userinit.exe", "winver.exe", "openshell", "openstreamms.exe", "osmsblock.exe",
    };

    private static TcpListener? _proxyListener;
    private static System.Threading.Timer? _syncTimer;
    private static int _backgroundStarted;
    private static int _proxyPort = BlockProxyPort;

    private static string ProgramDataDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "OpenStreamMS");

    private static string StatePath => Path.Combine(ProgramDataDir, "block-state.json");
    private static string StubPath  => Path.Combine(ProgramDataDir, "OsmsBlock.exe");
    private static string HostsPath => Path.Combine(Environment.SystemDirectory, @"drivers\etc\hosts");

    // ── API pública ────────────────────────────────────────────────────────────

    /// <summary>Reaplica el estado guardado al arrancar el servicio. No falla el arranque.</summary>
    public static void EnsureApplied()
    {
        BlockState state;
        lock (Gate)
        {
            state = LoadState();
            try { EnsureStub(); }
            catch (Exception ex) { Logger.Warning($"[Control] No se pudo crear el aviso de apps bloqueadas: {ex.Message}"); }
            try { ApplyHosts(state); }
            catch (Exception ex) { Logger.Warning($"[Control] No se pudo aplicar la lista de webs bloqueadas: {ex.Message}"); }
            try { ReconcileIfeoLocked(state); }
            catch (Exception ex) { Logger.Warning($"[Control] No se pudo aplicar la lista de apps bloqueadas: {ex.Message}"); }
            try { SyncSeatProxyLocked(state); }
            catch (Exception ex) { Logger.Warning($"[Control] No se pudo aplicar el proxy de los puestos: {ex.Message}"); }
        }
        EnsureBackground();
        EnforceRunningSafe(state);
    }

    public static BlockStatus Status()
    {
        lock (Gate) return BuildStatus(LoadState());
    }

    /// <summary>Estado actual, para el vigilante de apps que corre dentro de cada SeatAgent.</summary>
    public static BlockState CurrentState()
    {
        lock (Gate) return LoadState();
    }

    /// <summary>Sustituye la lista completa de webs bloqueadas y el interruptor general.</summary>
    public static BlockStatus SaveSites(bool enabled, IEnumerable<string>? domains)
    {
        var clean = new List<string>();
        foreach (var raw in domains ?? [])
        {
            var domain = NormalizeDomain(raw);
            if (domain is not null && !clean.Contains(domain, StringComparer.OrdinalIgnoreCase))
                clean.Add(domain);
        }
        lock (Gate)
        {
            var state = LoadState() with { SitesEnabled = enabled, Domains = clean };
            SaveState(state);
            ApplyHosts(state);
            SyncSeatProxyLocked(state);
            return BuildStatus(state);
        }
    }

    /// <summary>Sustituye la lista completa de aplicaciones bloqueadas.</summary>
    public static BlockStatus SaveApps(IEnumerable<string>? apps)
    {
        var clean = new List<string>();
        foreach (var raw in apps ?? [])
        {
            var app = NormalizeApp(raw);
            if (app is not null && !clean.Contains(app, StringComparer.OrdinalIgnoreCase))
                clean.Add(app);
        }
        BlockState state;
        BlockStatus status;
        lock (Gate)
        {
            var old = LoadState();
            EnsureStub();
            state = old with { Apps = clean };
            try
            {
                // En modo "puestos" no se toca IFEO (el aviso corre en cada SeatAgent); en modo
                // "all" se ponen las claves IFEO de las apps bloqueadas y se quitan las viejas.
                ReconcileIfeoLocked(state);
            }
            catch (Exception ex)
            {
                try { ReconcileIfeoLocked(old); } catch { }
                throw new InvalidOperationException($"No se pudo actualizar la lista de apps bloqueadas: {ex.Message}");
            }
            SaveState(state);
            status = BuildStatus(state);
        }
        EnforceRunningSafe(state);
        return status;
    }

    /// <summary>Cambia el ámbito (solo puestos o todo el equipo) y reaplica todo.</summary>
    public static BlockStatus SaveScope(string? scope)
    {
        string normalized = BlockScopes.Normalize(scope);
        BlockState state;
        BlockStatus status;
        lock (Gate)
        {
            var old = LoadState();
            state = old with { Scope = normalized };
            try { ReconcileIfeoLocked(state); }
            catch (Exception ex)
            {
                try { ReconcileIfeoLocked(old); } catch { }
                throw new InvalidOperationException($"No se pudo cambiar el ámbito de bloqueo: {ex.Message}");
            }
            SaveState(state);
            ApplyHosts(state);
            SyncSeatProxyLocked(state);
            status = BuildStatus(state);
        }
        EnforceRunningSafe(state);
        return status;
    }

    // ── Estado ─────────────────────────────────────────────────────────────────

    private sealed class BlockStateDto
    {
        public bool? SitesEnabled { get; set; }
        public string? Scope { get; set; }
        public List<string>? Domains { get; set; }
        public List<string>? Apps { get; set; }
    }

    private static BlockState LoadState()
    {
        try
        {
            if (!File.Exists(StatePath)) return new BlockState();
            var dto = JsonSerializer.Deserialize<BlockStateDto>(File.ReadAllText(StatePath), JsonOpts);
            if (dto is null) return new BlockState();
            return new BlockState(
                dto.SitesEnabled ?? true,
                BlockScopes.Normalize(dto.Scope),
                dto.Domains ?? [],
                dto.Apps ?? []);
        }
        catch
        {
            return new BlockState();
        }
    }

    private static void SaveState(BlockState state)
    {
        Directory.CreateDirectory(ProgramDataDir);
        var json = JsonSerializer.Serialize(state, JsonOpts);
        var tmp = StatePath + ".tmp";
        File.WriteAllText(tmp, json, new UTF8Encoding(false));
        File.Move(tmp, StatePath, overwrite: true);
    }

    private static BlockStatus BuildStatus(BlockState state)
    {
        int port = ReadApiPort();
        return new BlockStatus(
            state.SitesEnabled,
            BlockScopes.Normalize(state.Scope),
            state.DomainList.ToList(),
            state.AppList.ToList(),
            GetSeatUsers(),
            HostsPath,
            StubPath,
            $"http://127.0.0.1:{port}/proxy.pac");
    }

    private static int ReadApiPort()
    {
        try { return OpenStreamMS.Core.Helpers.ServiceConfig.ReadApiPort(); }
        catch { return 5000; }
    }

    /// <summary>Cuentas de Windows que usan los puestos configurados (normalmente osms-...).</summary>
    public static List<string> GetSeatUsers()
    {
        var result = new List<string>();
        try
        {
            string dir = AppContext.BaseDirectory;
            string sessionsFile = Path.Combine(dir, "sessions.json");
            string seatsFile = Path.Combine(dir, "seats.json");
            if (!File.Exists(sessionsFile) || !File.Exists(seatsFile)) return result;
            var sessions = JsonSerializer.Deserialize<List<SessionFileDto>>(File.ReadAllText(sessionsFile), JsonOpts) ?? [];
            var seats = JsonSerializer.Deserialize<List<SeatFileDto>>(File.ReadAllText(seatsFile), JsonOpts) ?? [];
            var seatSessions = seats
                .Where(s => s.SessionId is { } id && id != Guid.Empty)
                .Select(s => s.SessionId!.Value)
                .ToHashSet();
            string? consoleUser = ReadConsoleUser();
            foreach (var session in sessions)
            {
                if (!seatSessions.Contains(session.Id)) continue;
                string? user = session.Isolated
                    ? (string.IsNullOrWhiteSpace(session.IsolatedUsername)
                        ? OpenStreamMS.Core.Helpers.IsolatedUserManager.GetUsername(session.Id)
                        : session.IsolatedUsername)
                    : StripDomain(session.Username);
                if (string.IsNullOrWhiteSpace(user)) continue;
                // Un puesto que use la misma cuenta que la consola no se puede distinguir por usuario.
                if (consoleUser is not null && string.Equals(user, consoleUser, StringComparison.OrdinalIgnoreCase)) continue;
                if (!result.Contains(user, StringComparer.OrdinalIgnoreCase)) result.Add(user);
            }
        }
        catch (Exception ex)
        {
            Logger.Warning($"[Control] No se pudieron leer los usuarios de los puestos: {ex.Message}");
        }
        return result;
    }

    private sealed class SessionFileDto
    {
        public Guid Id { get; set; }
        public bool Isolated { get; set; }
        public string? Username { get; set; }
        public string? IsolatedUsername { get; set; }
    }

    private sealed class SeatFileDto
    {
        public Guid? SessionId { get; set; }
    }

    private static string? StripDomain(string? username)
    {
        if (string.IsNullOrWhiteSpace(username)) return null;
        string s = username.Trim();
        int slash = s.LastIndexOf('\\');
        if (slash >= 0) s = s[(slash + 1)..];
        return s.Trim();
    }

    private static string? ReadConsoleUser()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon");
            return (key?.GetValue("DefaultUserName") as string)?.Trim();
        }
        catch { return null; }
    }

    // ── Validación / normalización ─────────────────────────────────────────────

    /// <summary>Acepta "facebook.com", "https://www.facebook.com/x?y=1"… y devuelve el dominio base.</summary>
    public static string? NormalizeDomain(string? raw)
    {
        if (raw is null) return null;
        string s = raw.Trim();
        if (s.Length == 0) return null;
        int scheme = s.IndexOf("://", StringComparison.Ordinal);
        if (scheme >= 0) s = s[(scheme + 3)..];
        int at = s.IndexOf('@');
        if (at >= 0) s = s[(at + 1)..];
        int cut = s.IndexOfAny(['/', '?', '#']);
        if (cut >= 0) s = s[..cut];
        int colon = s.IndexOf(':');
        if (colon >= 0 && colon == s.LastIndexOf(':')) s = s[..colon];
        s = s.Trim().TrimEnd('.').ToLowerInvariant();
        if (s.StartsWith("www.", StringComparison.Ordinal)) s = s[4..];
        if (s.Length is 0 or > 253 || !s.Contains('.'))
            throw new ArgumentException($"'{raw.Trim()}' is not a valid website address. Use a domain like facebook.com.");
        if (IPAddress.TryParse(s, out _))
            throw new ArgumentException("Enter a domain name (for example example.com), not an IP address.");
        foreach (var label in s.Split('.'))
        {
            if (label.Length is 0 or > 63 || label[0] == '-' || label[^1] == '-')
                throw new ArgumentException($"'{raw.Trim()}' is not a valid website address.");
            foreach (char c in label)
                if (!char.IsAsciiLetterOrDigit(c) && c != '-' && c != '_')
                    throw new ArgumentException($"'{raw.Trim()}' is not a valid website address.");
        }
        var tld = s[(s.LastIndexOf('.') + 1)..];
        if (tld.Length < 2 || (!tld.All(char.IsAsciiLetter) && !tld.StartsWith("xn--", StringComparison.Ordinal)))
            throw new ArgumentException($"'{raw.Trim()}' is not a valid website address.");
        return s;
    }

    /// <summary>Acepta "chrome.exe", "Chrome" o una ruta y devuelve el nombre del ejecutable en minúsculas.</summary>
    public static string? NormalizeApp(string? raw)
    {
        if (raw is null) return null;
        string s = raw.Trim().Trim('"');
        if (s.Length == 0) return null;
        int slash = s.LastIndexOfAny(['\\', '/']);
        if (slash >= 0) s = s[(slash + 1)..];
        s = s.ToLowerInvariant();
        if (!s.EndsWith(".exe", StringComparison.Ordinal)) s += ".exe";
        if (s.Length > 120 || !Regex.IsMatch(s, @"^[a-z0-9][a-z0-9._\- ]*\.exe$"))
            throw new ArgumentException($"'{raw.Trim()}' is not a valid program name. Use the executable name, for example chrome.exe.");
        if (ProtectedApps.Contains(s))
            throw new ArgumentException($"'{s}' is a core Windows process and cannot be blocked.");
        return s;
    }

    // ── Bloqueo de webs: hosts (todo el equipo) o PAC por usuario (puestos) ────

    private static void ApplyHosts(BlockState state)
    {
        bool global = BlockScopes.Normalize(state.Scope) == BlockScopes.All
                      && state.SitesEnabled && state.DomainList.Count > 0;
        string current = File.Exists(HostsPath) ? File.ReadAllText(HostsPath) : "";
        bool hasBlock = current.Contains(StartMarker, StringComparison.Ordinal) ||
                        current.Contains(EndMarker, StringComparison.Ordinal);
        if (!global && !hasBlock) return;

        string body = StripManagedBlock(current);
        var sb = new StringBuilder(body);
        if (global)
        {
            if (sb.Length > 0) sb.Append("\r\n\r\n");
            sb.Append(StartMarker).Append("\r\n");
            foreach (var domain in state.DomainList)
            {
                sb.Append("0.0.0.0 ").Append(domain).Append("\r\n");
                sb.Append("0.0.0.0 www.").Append(domain).Append("\r\n");
            }
            sb.Append(EndMarker).Append("\r\n");
        }
        else if (sb.Length > 0)
        {
            sb.Append("\r\n");
        }
        string next = sb.ToString();
        if (next == current) return;
        File.WriteAllText(HostsPath, next, new UTF8Encoding(false));
        FlushDns();
    }

    private static string StripManagedBlock(string text)
    {
        var kept = new List<string>();
        bool skipping = false;
        foreach (var line in text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
        {
            string t = line.Trim();
            if (t == StartMarker) { skipping = true; continue; }
            if (skipping) { if (t == EndMarker) skipping = false; continue; }
            kept.Add(line.TrimEnd());
        }
        return string.Join("\r\n", kept).TrimEnd('\r', '\n');
    }

    private static void FlushDns()
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo("ipconfig.exe", "/flushdns")
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            });
            p?.WaitForExit(4000);
        }
        catch (Exception ex)
        {
            Logger.Warning($"[Control] No se pudo vaciar la caché DNS: {ex.Message}");
        }
    }

    // ── PAC + proxy local para bloquear webs solo en los puestos ───────────────

    /// <summary>Script PAC que se sirve en /proxy.pac y usan las cuentas de los puestos.</summary>
    public static string BuildPacScript()
    {
        BlockState state;
        lock (Gate) state = LoadState();
        bool active = BlockScopes.Normalize(state.Scope) == BlockScopes.Seats
                      && state.SitesEnabled && state.DomainList.Count > 0;
        var sb = new StringBuilder();
        sb.Append("function FindProxyForURL(url, host) {\n");
        if (!active)
        {
            sb.Append("  return \"DIRECT\";\n}\n");
            return sb.ToString();
        }
        sb.Append("  var h = String(host || '').toLowerCase();\n");
        sb.Append("  if (h.charAt(h.length - 1) === '.') h = h.slice(0, -1);\n");
        sb.Append("  var blocked = [");
        for (int i = 0; i < state.DomainList.Count; i++)
        {
            if (i > 0) sb.Append(", ");
            sb.Append('"').Append(state.DomainList[i]).Append('"');
        }
        sb.Append("];\n");
        sb.Append("  for (var i = 0; i < blocked.length; i++) {\n");
        sb.Append("    var d = blocked[i];\n");
        sb.Append("    if (h === d || (h.length > d.length && h.slice(h.length - d.length - 1) === '.' + d)) {\n");
        sb.Append("      return \"PROXY 127.0.0.1:").Append(_proxyPort).Append("\";\n");
        sb.Append("    }\n");
        sb.Append("  }\n");
        sb.Append("  return \"DIRECT\";\n}\n");
        return sb.ToString();
    }

    private static void EnsureBackground()
    {
        if (Interlocked.Exchange(ref _backgroundStarted, 1) == 1) return;
        try { StartProxy(); }
        catch (Exception ex) { Logger.Warning($"[Control] No se pudo abrir el proxy local de bloqueo: {ex.Message}"); }
        _syncTimer = new System.Threading.Timer(_ =>
        {
            try
            {
                BlockState state;
                lock (Gate)
                {
                    state = LoadState();
                    SyncSeatProxyLocked(state);
                }
                EnforceRunningSafe(state);
            }
            catch { /* el siguiente tick lo reintenta */ }
        }, null, 2000, 5000);
    }

    private static void StartProxy()
    {
        TcpListener? listener = null;
        for (int port = BlockProxyPort; port < BlockProxyPort + BlockProxyPortTries; port++)
        {
            try
            {
                var l = new TcpListener(IPAddress.Loopback, port);
                l.Start();
                listener = l;
                _proxyPort = port;
                break;
            }
            catch (SocketException) { }
        }
        if (listener is null)
        {
            Logger.Warning("[Control] Puertos locales de bloqueo ocupados; las webs de los puestos se bloquean igualmente (conexión rechazada).");
            return;
        }
        _proxyListener = listener;
        _ = Task.Run(async () =>
        {
            while (true)
            {
                TcpClient client;
                try { client = await listener.AcceptTcpClientAsync().ConfigureAwait(false); }
                catch { break; }
                _ = Task.Run(() => HandleProxyClient(client));
            }
        });
    }

    private static async Task HandleProxyClient(TcpClient client)
    {
        try
        {
            using (client)
            using (var stream = client.GetStream())
            {
                var buffer = new byte[8192];
                using var cts = new CancellationTokenSource(3000);
                int n = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), cts.Token).ConfigureAwait(false);
                string request = n > 0 ? Encoding.ASCII.GetString(buffer, 0, n) : "";
                bool connect = request.StartsWith("CONNECT ", StringComparison.OrdinalIgnoreCase);
                string head = "HTTP/1.1 403 Forbidden\r\nCache-Control: no-store\r\nConnection: close\r\n";
                if (connect)
                {
                    head += "Content-Length: 0\r\n\r\n";
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(head), cts.Token).ConfigureAwait(false);
                }
                else
                {
                    const string body =
                        "<!doctype html><html><head><meta charset=\"utf-8\"><title>Blocked by OpenStreamMS</title>" +
                        "<style>body{font-family:'Segoe UI',Arial,sans-serif;background:#111827;color:#e5e7eb;display:flex;" +
                        "align-items:center;justify-content:center;height:100vh;margin:0}div{max-width:540px;text-align:center;" +
                        "padding:24px}h1{font-size:26px;margin:0 0 12px}p{color:#9ca3af;line-height:1.55}</style></head><body><div>" +
                        "<h1>This website is blocked</h1><p>Blocked by OpenStreamMS on this seat.<br>Open the OpenStreamMS " +
                        "dashboard &rarr; Control to unblock it.</p></div></body></html>";
                    var bodyBytes = Encoding.UTF8.GetBytes(body);
                    head += "Content-Type: text/html; charset=utf-8\r\nContent-Length: " + bodyBytes.Length + "\r\n\r\n";
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(head), cts.Token).ConfigureAwait(false);
                    await stream.WriteAsync(bodyBytes, cts.Token).ConfigureAwait(false);
                }
            }
        }
        catch { /* cliente cerrado o timeout */ }
    }

    /// <summary>
    /// Deja la configuración de proxy automático (AutoConfigURL) de las cuentas de los puestos
    /// apuntando al PAC de este servicio, o la quita cuando no toca. Se llama con Gate cogido.
    /// </summary>
    private static void SyncSeatProxyLocked(BlockState state)
    {
        bool active = BlockScopes.Normalize(state.Scope) == BlockScopes.Seats
                      && state.SitesEnabled && state.DomainList.Count > 0;
        int apiPort = ReadApiPort();
        string baseUrl = $"http://127.0.0.1:{apiPort}/proxy.pac?osms=1";
        string url = active ? baseUrl + "&v=" + StateVersion(state) : "";

        var targetSids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (active)
        {
            foreach (var user in GetSeatUsers())
            {
                string? sid = TryGetSid(user);
                if (sid is not null) targetSids.Add(sid);
            }
        }

        string[] hives;
        try { hives = Registry.Users.GetSubKeyNames(); }
        catch { return; }

        foreach (var sid in hives)
        {
            if (sid.StartsWith(".", StringComparison.Ordinal) ||
                sid.EndsWith("_Classes", StringComparison.OrdinalIgnoreCase)) continue;
            string keyPath = sid + @"\Software\Microsoft\Windows\CurrentVersion\Internet Settings";
            bool want = active && targetSids.Contains(sid);
            try
            {
                string? current;
                using (var ro = Registry.Users.OpenSubKey(keyPath, writable: false))
                    current = ro?.GetValue("AutoConfigURL") as string;

                if (want)
                {
                    if (string.Equals(current, url, StringComparison.Ordinal)) continue;
                    using var key = Registry.Users.CreateSubKey(keyPath);
                    if (key is null) continue;
                    key.SetValue("AutoConfigURL", url, RegistryValueKind.String);
                    Logger.Log($"[Control] PAC de bloqueo aplicado a {sid}.");
                }
                else if (IsOurPacUrl(current))
                {
                    using var key = Registry.Users.OpenSubKey(keyPath, writable: true);
                    if (key is null) continue;
                    key.DeleteValue("AutoConfigURL", throwOnMissingValue: false);
                    Logger.Log($"[Control] PAC de bloqueo quitado de {sid}.");
                }
            }
            catch (Exception ex)
            {
                Logger.Log($"[Control] No se pudo actualizar el proxy de {sid}: {ex.Message}");
            }
        }
    }

    private static string StateVersion(BlockState state)
    {
        string raw = (state.SitesEnabled ? "1|" : "0|") +
                     string.Join("|", state.DomainList.OrderBy(d => d, StringComparer.OrdinalIgnoreCase));
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(raw));
        return Convert.ToHexString(hash, 0, 4).ToLowerInvariant();
    }

    private static bool IsOurPacUrl(string? url) =>
        url is not null &&
        url.StartsWith("http://127.0.0.1:", StringComparison.OrdinalIgnoreCase) &&
        url.Contains("/proxy.pac?osms=1", StringComparison.OrdinalIgnoreCase);

    private static string? TryGetSid(string username)
    {
        try { return ((SecurityIdentifier)new NTAccount(username).Translate(typeof(SecurityIdentifier))).Value; }
        catch { return null; }
    }

    // ── Bloqueo de apps: IFEO solo en modo "all"; en "seats" vigila cada SeatAgent ──

    /// <summary>
    /// Deja las claves Image File Execution Options coherentes con el estado:
    ///  - "all": una clave por app bloqueada apuntando a OsmsBlock.exe (bloqueo total).
    ///  - "seats": ninguna clave nuestra (la consola no se toca; el SeatAgent de cada puesto
    ///    cierra las apps bloqueadas dentro de su sesión y muestra el aviso).
    /// También limpia claves nuestras de apps que ya no estén bloqueadas. Se llama con Gate cogido.
    /// </summary>
    private static void ReconcileIfeoLocked(BlockState state)
    {
        var desired = BlockScopes.Normalize(state.Scope) == BlockScopes.All
            ? new HashSet<string>(state.AppList, StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var stale = new List<string>();
        try
        {
            using var baseKey = Registry.LocalMachine.OpenSubKey(IfeoBase, writable: true);
            if (baseKey is not null)
            {
                foreach (var sub in baseKey.GetSubKeyNames())
                {
                    try
                    {
                        using var k = baseKey.OpenSubKey(sub, writable: false);
                        if (k?.GetValue("Debugger") is string dbg &&
                            string.Equals(dbg.Trim().Trim('"'), StubPath, StringComparison.OrdinalIgnoreCase) &&
                            !desired.Contains(sub))
                            stale.Add(sub);
                    }
                    catch { }
                }
            }
        }
        catch { }
        foreach (var app in stale) RemoveIfeo(app);
        foreach (var app in desired) ApplyIfeo(app);
    }

    private static void EnsureStub()
    {
        Directory.CreateDirectory(ProgramDataDir);
        using var res = typeof(ContentBlocker).Assembly.GetManifestResourceStream(StubResourceName)
            ?? throw new InvalidOperationException("Falta el recurso del aviso de bloqueo (OsmsBlock.exe).");
        using var ms = new MemoryStream();
        res.CopyTo(ms);
        byte[] bytes = ms.ToArray();
        try
        {
            if (File.Exists(StubPath))
            {
                byte[] existing = File.ReadAllBytes(StubPath);
                if (existing.Length == bytes.Length && existing.AsSpan().SequenceEqual(bytes)) return;
            }
        }
        catch { }
        string tmp = StubPath + ".tmp";
        File.WriteAllBytes(tmp, bytes);
        File.Move(tmp, StubPath, overwrite: true);
    }

    private static void ApplyIfeo(string app)
    {
        using var key = Registry.LocalMachine.CreateSubKey($@"{IfeoBase}\{app}", writable: true)
            ?? throw new InvalidOperationException("No se pudo abrir el registro de Image File Execution Options.");
        key.SetValue("Debugger", StubPath, RegistryValueKind.String);
    }

    private static void RemoveIfeo(string app)
    {
        string path = $@"{IfeoBase}\{app}";
        using (var key = Registry.LocalMachine.OpenSubKey(path, writable: true))
        {
            if (key is null) return;
            if (key.GetValue("Debugger") is string dbg &&
                string.Equals(dbg.Trim().Trim('"'), StubPath, StringComparison.OrdinalIgnoreCase))
                key.DeleteValue("Debugger", throwOnMissingValue: false);
            if (key.ValueCount == 0 && key.SubKeyCount == 0)
            {
                key.Close();
                Registry.LocalMachine.DeleteSubKey(path, throwOnMissingSubKey: false);
            }
        }
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern uint WTSGetActiveConsoleSessionId();

    private static void EnforceRunningSafe(BlockState state)
    {
        try { EnforceRunning(state); }
        catch (Exception ex) { Logger.Log($"[Control] No se pudieron cerrar apps bloqueadas: {ex.Message}"); }
    }

    /// <summary>Cierra las copias ya abiertas de las apps bloqueadas en las sesiones que correspondan.</summary>
    private static void EnforceRunning(BlockState state)
    {
        if (state.AppList.Count == 0) return;
        bool all = BlockScopes.Normalize(state.Scope) == BlockScopes.All;
        uint console = WTSGetActiveConsoleSessionId();
        foreach (var app in state.AppList)
        {
            string procName = Path.GetFileNameWithoutExtension(app);
            if (string.IsNullOrEmpty(procName)) continue;
            Process[] procs;
            try { procs = Process.GetProcessesByName(procName); }
            catch { continue; }
            foreach (var proc in procs)
            {
                try
                {
                    int session = proc.SessionId;
                    if (session == 0) continue; // servicios / sesión del sistema
                    if (!all)
                    {
                        if (console == WTS_ACTIVE_CONSOLE) continue;
                        if ((uint)session == console) continue; // la consola no se toca en modo puestos
                    }
                    if (string.Equals(proc.ProcessName, "OpenStreamMS", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(proc.ProcessName, "OsmsBlock", StringComparison.OrdinalIgnoreCase)) continue;
                    Logger.Log($"[Control] Cerrando '{app}' en la sesión {session} (bloqueada).");
                    proc.Kill(entireProcessTree: true);
                }
                catch { }
                finally { proc.Dispose(); }
            }
        }
    }
}
