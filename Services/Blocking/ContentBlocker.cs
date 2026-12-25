using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace OpenStreamMS.Services.Blocking;

/// <summary>Estado persistido del control de contenido (webs bloqueadas y apps bloqueadas).</summary>
public sealed record BlockState(bool SitesEnabled = true, List<string>? Domains = null, List<string>? Apps = null)
{
    public List<string> DomainList => Domains ?? [];
    public List<string> AppList => Apps ?? [];
}

/// <summary>Lo que ve el panel en GET /api/block/status.</summary>
public sealed record BlockStatus(bool SitesEnabled, List<string> Domains, List<string> Apps, string HostsPath, string BlockerPath);

/// <summary>
/// Control de contenido del PC: bloquea páginas web (sección gestionada en el fichero hosts de
/// Windows) y bloquea aplicaciones (Image File Execution Options apuntando a un aviso propio).
/// Los dos cambios son del equipo, así que valen para la consola y para todos los puestos.
/// </summary>
public static class ContentBlocker
{
    private const string StartMarker = "# >>> OpenStreamMS site blocklist (managed) >>>";
    private const string EndMarker   = "# <<< OpenStreamMS site blocklist (managed) <<<";
    private const string IfeoBase    = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Image File Execution Options";
    private const string StubResourceName = "OpenStreamMS.OsmsBlock.exe";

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

    private static string ProgramDataDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "OpenStreamMS");

    private static string StatePath => Path.Combine(ProgramDataDir, "block-state.json");
    private static string StubPath  => Path.Combine(ProgramDataDir, "OsmsBlock.exe");
    private static string HostsPath => Path.Combine(Environment.SystemDirectory, @"drivers\etc\hosts");

    // ── API pública ────────────────────────────────────────────────────────────

    /// <summary>Reaplica el estado guardado (hosts + IFEO) al arrancar el servicio. No falla el arranque.</summary>
    public static void EnsureApplied()
    {
        lock (Gate)
        {
            var state = LoadState();
            try { EnsureStub(); }
            catch (Exception ex) { Logger.Warning($"[Control] No se pudo crear el aviso de apps bloqueadas: {ex.Message}"); }
            try { ApplyHosts(state); }
            catch (Exception ex) { Logger.Warning($"[Control] No se pudo aplicar la lista de webs bloqueadas: {ex.Message}"); }
            foreach (var app in state.AppList)
            {
                try { ApplyIfeo(app); }
                catch (Exception ex) { Logger.Warning($"[Control] No se pudo bloquear '{app}': {ex.Message}"); }
            }
        }
    }

    public static BlockStatus Status()
    {
        lock (Gate) return BuildStatus(LoadState());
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
        lock (Gate)
        {
            var old = LoadState();
            EnsureStub();
            var added = clean.Where(a => !old.AppList.Contains(a, StringComparer.OrdinalIgnoreCase)).ToList();
            var removed = old.AppList.Where(a => !clean.Contains(a, StringComparer.OrdinalIgnoreCase)).ToList();
            try
            {
                foreach (var app in removed) RemoveIfeo(app);
                foreach (var app in added) ApplyIfeo(app);
            }
            catch (Exception ex)
            {
                // Deshacer lo que se haya podido aplicar a medias.
                foreach (var app in added) { try { RemoveIfeo(app); } catch { } }
                foreach (var app in removed) { try { ApplyIfeo(app); } catch { } }
                throw new InvalidOperationException($"No se pudo actualizar la lista de apps bloqueadas: {ex.Message}");
            }
            var state = old with { Apps = clean };
            SaveState(state);
            return BuildStatus(state);
        }
    }

    // ── Estado ─────────────────────────────────────────────────────────────────

    private static BlockState LoadState()
    {
        try
        {
            if (!File.Exists(StatePath)) return new BlockState();
            var state = JsonSerializer.Deserialize<BlockState>(File.ReadAllText(StatePath), JsonOpts);
            if (state is null) return new BlockState();
            return new BlockState(state.SitesEnabled, state.DomainList, state.AppList);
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

    private static BlockStatus BuildStatus(BlockState state) =>
        new(state.SitesEnabled, state.DomainList.ToList(), state.AppList.ToList(), HostsPath, StubPath);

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

    // ── Bloqueo de webs: fichero hosts ─────────────────────────────────────────

    private static void ApplyHosts(BlockState state)
    {
        string current = File.Exists(HostsPath) ? File.ReadAllText(HostsPath) : "";
        string body = StripManagedBlock(current);
        var sb = new StringBuilder(body);
        if (state.SitesEnabled && state.DomainList.Count > 0)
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
        File.WriteAllText(HostsPath, sb.ToString(), new UTF8Encoding(false));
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

    // ── Bloqueo de apps: Image File Execution Options ─────────────────────────

    private static void EnsureStub()
    {
        Directory.CreateDirectory(ProgramDataDir);
        using var res = typeof(ContentBlocker).Assembly.GetManifestResourceStream(StubResourceName)
            ?? throw new InvalidOperationException("Falta el recurso del aviso de bloqueo (OsmsBlock.exe).");
        if (File.Exists(StubPath) && new FileInfo(StubPath).Length == res.Length) return;
        string tmp = StubPath + ".tmp";
        using (var fs = File.Create(tmp)) res.CopyTo(fs);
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
}
