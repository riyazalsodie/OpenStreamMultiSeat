using Microsoft.Win32;
using OpenStreamMS.Core.Api;
using OpenStreamMS.Core.Helpers;
using OpenStreamMS.Services;
using OpenStreamMS.Services.OpenStream;
using OpenStreamMS.Services.Session;
using OpenStreamMS.Services.TrayApp;
using OpenStreamMS.Services.Drivers;
using Scalar.AspNetCore;
using System.Diagnostics;
using System.Net;
using System.Security.Principal;

const string ServiceName    = "OpenStreamMS";
const string ServiceDisplay = "OpenStreamMS - Game Streaming Service";
const string ServiceDesc    = "Creates an RDP session for the streaming user and launches Sunshine in it.";

// Se instala y desinstala con OpenStreamMS-Setup.exe (Inno Setup), que llama a estos comandos.
var command = args.Length > 0 ? args[0].ToLowerInvariant() : "--help";

switch (command)
{
    case "--run":
        await RunService(args);
        break;
    case "--install":
        AttachParentConsole();
        Install(silent: args.Contains("--silent"));
        break;
    case "--uninstall":
        AttachParentConsole();
        Uninstall(silent: args.Contains("--silent"));
        break;
    case "--purge-data":
        // Desinstalación con "borrar todos los datos": lo que queda fuera de la carpeta del programa.
        AttachParentConsole();
        RequireAdmin();
        RunSc($"stop \"{ServiceName}\"");   // que no vuelva a crear lo que se borra
        Environment.Exit(OpenStreamMS.Core.Helpers.DataPurge.Run());
        break;
    case "--tray":
        RunTray();
        break;
    case "--open":
        // Menú Inicio y escritorio: el panel en su ventana (y el icono de bandeja si no estaba).
        RunTray(showWindow: true);
        break;
    case "--audio-relay":
        // Sesiones compuestas: lleva el sonido de un miembro a la sesión del teclado (lo lanza el servicio).
        Environment.Exit(OpenStreamMS.Services.Audio.AudioRelay.Run(args));
        break;
    case "--input-relay":
        // Sesiones compuestas: teclado y ratón de su Sunshine en otro miembro (lo lanza el servicio como SYSTEM).
        Environment.Exit(OpenStreamMS.Services.Input.InputRelay.Run());
        break;
    case "--xbox-bt-relay":
        // Mando Xbox Bluetooth en un puesto o stream: lo lee por XInput en la consola (lo lanza el servicio como SYSTEM).
        Environment.Exit(OpenStreamMS.Services.Gamepad.XboxBluetoothRelay.Run(args));
        break;
    case "--hud":
        // HUD de una sesión de stream o de puesto (lo lanza el servicio dentro de la sesión).
        RunHud();
        break;
    case "--display":
        // Puestos locales: operaciones de pantalla en la sesión de consola (lanzado por el servicio).
        Environment.Exit(OpenStreamMS.Services.Seats.ConsoleDisplay.RunCommand(args));
        break;
    case "--identify":
        // Puestos locales: identificar monitor, audio o dispositivos en la consola (lanzado por el servicio).
        Environment.Exit(OpenStreamMS.Services.Seats.SeatIdentify.RunCommand(args));
        break;
    case "--seat-agent":
        // Puestos locales: agente de captura en la sesión del puesto
        if (args.Length < 2)
        {
            AttachParentConsole();
            Console.Error.WriteLine("ERROR: Falta el nombre de la tubería para --seat-agent.");
            Environment.Exit(1);
        }
        {
            // Opcionales: --output \\.\DISPLAYn (salida a capturar), --no-audio (mitad de la consola)
            // y --exclusive (puesto exclusivo: Sunshine en pausa).
            int outIdx = Array.IndexOf(args, "--output");
            string? output = outIdx > 0 && outIdx + 1 < args.Length ? args[outIdx + 1] : null;
            Environment.Exit(OpenStreamMS.Services.Seats.SeatAgent.Run(args[1], output, audio: !args.Contains("--no-audio"),
                                                                       exclusive: args.Contains("--exclusive")));
        }
        break;
    case "--seat-host":
        // Puestos locales: presentador en la sesión de consola
        if (args.Length < 2)
        {
            AttachParentConsole();
            Console.Error.WriteLine("ERROR: Falta el nombre de la tubería para --seat-host.");
            Environment.Exit(1);
        }
        Guid hostSeatId = args.Length > 2 && Guid.TryParse(args[2], out var sid) ? sid : Guid.Empty;
        Environment.Exit(OpenStreamMS.Services.Seats.SeatHost.RunStandalone(args[1], hostSeatId));
        break;
    case "--remove-deps":
        // Desinstalación con "quitar también las dependencias": ViGEmBus y HidHide.
        AttachParentConsole();
        RequireAdmin();
        RemoveDependencies();
        break;
    case "--diagnostics":
        // Paquete de diagnóstico sin el panel: --diagnostics [salida.zip] [--days N]
        AttachParentConsole();
        RequireAdmin();
        Environment.Exit(OpenStreamMS.Core.Api.DiagnosticsEndpoints.RunCli(args));
        break;
    case "--help":
    case "-h":
        AttachParentConsole();
        PrintHelp();
        break;
    default:
        AttachParentConsole();
        Console.Error.WriteLine($"Unknown command: '{args[0]}'");
        Console.Error.WriteLine("Use --help to see available commands.");
        Environment.Exit(1);
        break;
}

// ── service runner ────────────────────────────────────────────────────────────

static async Task RunService(string[] args)
{
    var config = ServiceConfig.Load();
    Logger.SetThreshold(config.LogThreshold);

    // Secretos fuera del alcance de los demás usuarios del equipo (puestos, sesiones de streaming).
    SecureFile.RestrictToAdmins(ServiceConfig.FilePath);
    SecureFile.RestrictToAdmins(StreamSessionService.SessionsFilePath);
    var programData = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "OpenStreamMS");
    SecureFile.RestrictToAdmins(Path.Combine(programData, "state"));
    SecureFile.RestrictToAdmins(Path.Combine(programData, "state-index"));
    ServiceConfig.PublishApiPort(config.ApiPort);
    ServiceConfig.PublishTrayIcon(config);
    // "Una sesión por usuario" de Windows: si una caída la dejó a 0 en medio de una conexión, como estaba.
    SingleSessionPerUser.RestoreSaved();

    var builder = WebApplication.CreateBuilder(args);

    // Raíz del contenido = directorio del exe (para encontrar wwwroot correctamente)
    builder.Host.UseContentRoot(AppDomain.CurrentDomain.BaseDirectory);
    builder.Host.UseWindowsService(options => options.ServiceName = ServiceName);
    // Dirección de escucha según Ajustes → Red (solo este PC = 127.0.0.1). Va como configuración
    // de Kestrel para poder cambiarla desde el panel sin reiniciar el servicio.
    var listenAddress = new PanelListenAddress(PanelNetworkAccess.ListenUrl(config.PanelAccess, config.ApiPort));
    ((IConfigurationBuilder)builder.Configuration).Add(listenAddress);
    builder.Services.AddSingleton(listenAddress);
    // La regla del firewall, como pide el modo. Sustituye la de versiones anteriores, que abría el
    // puerto en todos los perfiles (también en redes públicas) y a cualquier origen.
    _ = Task.Run(() =>
    {
        if (!PanelNetworkAccess.ApplyFirewallRule(config.PanelAccess, config.ApiPort))
            Logger.Error($"[Service] No se pudo crear la regla del firewall \"{PanelNetworkAccess.FirewallRuleName}\".");
    });

    builder.Services.AddSingleton(config);
    builder.Services.AddSingleton<StreamSessionService>();
    builder.Services.AddSingleton<SunshineProxy>();
    builder.Services.AddSingleton<RdpWrapperManager>();
    builder.Services.AddSingleton<ViGEmBusManager>();
    builder.Services.AddSingleton<HidHideManager>();
    builder.Services.AddSingleton<OpenStreamMS.Services.Seats.SeatManager>();
    builder.Services.AddSingleton<OpenStreamMS.Services.Metrics.SystemMetrics>();
    builder.Services.AddSingleton<OpenStreamMS.Services.Extensions.ExtensionManager>();
    builder.Services.AddSingleton(sp => new OpenStreamMS.Services.Updates.UpdateChecker(sp.GetRequiredService<ServiceConfig>()));
    builder.Services.AddSingleton(sp => new OpenStreamMS.Services.Updates.UpdateInstaller(sp.GetRequiredService<OpenStreamMS.Services.Updates.UpdateChecker>()));
    builder.Services.AddHostedService<OpenStreamService>();
    builder.Services.AddHostedService<OpenStreamMS.Services.OpenStream.ActiveStreamsMonitor>();
    builder.Services.AddHostedService<OpenStreamMS.Services.Gamepad.GamepadSessionIsolation>();
    builder.Services.AddHostedService(sp => sp.GetRequiredService<OpenStreamMS.Services.Seats.SeatManager>());

    builder.Services.ConfigureHttpJsonOptions(options =>
        options.SerializerOptions.Converters.Add(
            new System.Text.Json.Serialization.JsonStringEnumConverter()));

    builder.Services.AddOpenApi(opt =>
    {
        opt.AddDocumentTransformer((doc, _, _) =>
        {
            doc.Info.Title       = "OpenStreamMS API";
            doc.Info.Version     = "v1";
            doc.Info.Description = "API REST para gestionar sesiones de streaming con Sunshine y RDP.";
            return Task.CompletedTask;
        });
    });

    var app = builder.Build();

    // Control de contenido: reaplica las webs y apps bloqueadas que guardó el panel.
    OpenStreamMS.Services.Blocking.ContentBlocker.EnsureApplied();

    // ── Desde dónde se atiende (Ajustes → Red) ────────────────────────────────
    // Con "solo este PC" ya no se escucha fuera de 127.0.0.1; con "redes locales" se rechaza aquí
    // lo que venga de fuera aunque el firewall esté apagado o lo deje pasar.
    app.Use(async (ctx, next) =>
    {
        var remote = ctx.Connection.RemoteIpAddress;
        if (!PanelNetworkAccess.Allows(config.PanelAccess, remote))
        {
            if (PanelNetworkAccess.FirstRejectionInAWhile(remote))
                Logger.Warning($"[Service] Conexión al panel rechazada desde {remote} (acceso: {PanelNetworkAccess.Normalize(config.PanelAccess)}).");
            ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }
        await next();
    });

    // ── Cabeceras de seguridad y freno a peticiones de otros sitios ───────────
    app.Use(async (ctx, next) =>
    {
        var headers = ctx.Response.Headers;
        headers["X-Content-Type-Options"]  = "nosniff";
        headers["X-Frame-Options"]         = "DENY";
        headers["Content-Security-Policy"] = "frame-ancestors 'none'";
        // same-origin y no no-referrer: con no-referrer el navegador manda "Origin: null" en
        // los formularios propios (login) y el freno de abajo los tomaría por ajenos.
        headers["Referrer-Policy"]         = "same-origin";

        // Una web cualquiera abierta en un navegador de la red podría lanzar POST contra el
        // panel (apagar el PC, borrar sesiones…) aprovechando credenciales Basic recordadas.
        // Los navegadores marcan esas peticiones con Origin / Sec-Fetch-Site.
        if (!HttpMethods.IsGet(ctx.Request.Method) && !HttpMethods.IsHead(ctx.Request.Method) &&
            IsCrossSite(ctx.Request))
        {
            ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }
        await next();
    });

    // ── Request Culture Middleware (resuelve idioma del request) ──────────────
    app.UseMiddleware<RequestCultureMiddleware>();

    // ── Middleware de autenticación (debe ir antes de static files) ───────────
    app.Use(async (ctx, next) =>
    {
        var path = ctx.Request.Path.Value ?? "/";
        var cfg  = ctx.RequestServices.GetRequiredService<ServiceConfig>();

        // Rutas públicas que no necesitan autenticación
        if (IsPublicPath(path)) { await next(); return; }

        // Icono de bandeja de la consola: solo lo que muestra su menú, sin contraseña.
        // "Viene de este PC" no basta: los puestos y las sesiones de streaming también son
        // este PC, con otros usuarios. Se exige que el proceso esté en la sesión de la consola.
        if (IsTrayRequest(ctx) && IsConsoleLocal(ctx))
        {
            ctx.Items[SessionEndpoints.TrayRequestItem] = true;   // la respuesta va sin credenciales de Sunshine
            await next();
            return;
        }

        // App Steam de una sesión compuesta: la lanza su Sunshine, con el usuario de la sesión del
        // teclado. Solo abrir/cerrar Big Picture, y solo desde la sesión de Windows de esa compuesta.
        if (IsCompositeSteamRequest(ctx))
        {
            await next();
            return;
        }

        // HUD de una sesión (Ctrl+Alt+H / Guía + Back): solo lectura, y solo desde la sesión de
        // Windows de una sesión en marcha.
        if (IsHudRequest(ctx, out var hudSession))
        {
            ctx.Items[HudEndpoints.CallerSessionItem] = hudSession;
            await next();
            return;
        }

        // Primera vez: aún no se han configurado credenciales → pantalla de setup
        if (string.IsNullOrEmpty(cfg.AdminUsername))
        {
            if (path.StartsWith("/api/", StringComparison.OrdinalIgnoreCase))
                ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
            else
                ctx.Response.Redirect("/setup.html");
            return;
        }

        // ¿Autenticado? (cookie o Basic Auth)
        if (AuthService.IsAuthenticated(ctx, cfg)) { await next(); return; }

        // No autenticado
        if (path.StartsWith("/api/", StringComparison.OrdinalIgnoreCase))
        {
            ctx.Response.StatusCode = 401;
            ctx.Response.Headers["WWW-Authenticate"] = "Basic realm=\"OpenStreamMS\"";
        }
        else
        {
            ctx.Response.Redirect("/login.html");
        }
    });

    // ── Archivos estáticos (wwwroot/) ─────────────────────────────────────────
    // UseDefaultFiles mapea / → /index.html y debe ir antes de UseStaticFiles
    app.UseDefaultFiles();
    app.UseStaticFiles(new Microsoft.AspNetCore.Builder.StaticFileOptions
    {
        // no-cache + must-revalidate: el navegador SÍ cachea pero revalida cada vez
        // (ETag/Last-Modified). Resultado: 304 si no cambió, 200 con la versión nueva
        // si cambió. Sin esto, los .js/.css cacheados pueden quedarse desincronizados
        // del .html y disparar ReferenceError al llamar funciones nuevas.
        OnPrepareResponse = ctx =>
            ctx.Context.Response.Headers["Cache-Control"] = "no-cache, must-revalidate"
    });

    // ── Endpoints de autenticación ────────────────────────────────────────────
    app.MapPost("/login", async (HttpContext ctx, ServiceConfig cfg) =>
    {
        var form     = await ctx.Request.ReadFormAsync();
        var username = form["username"].ToString().Trim();
        var password = form["password"].ToString();

        var ip = ctx.Connection.RemoteIpAddress;
        if (AuthService.IsLockedOut(ip))
            return Results.Redirect("/login.html?error=1");

        bool ok = AuthService.VerifyPassword(cfg, username, password);
        AuthService.RecordAttempt(ip, ok);
        if (!ok)
        {
            Logger.Warning($"[Auth] Login fallido desde {ip}: '{username}'");
            return Results.Redirect("/login.html?error=1");
        }

        AuthService.SetAuthCookie(ctx.Response, cfg, username);
        Logger.Log($"[Auth] Login correcto: {username}");
        return Results.Redirect("/");
    });

    app.MapPost("/setup", async (HttpContext ctx, ServiceConfig cfg) =>
    {
        // Solo disponible si todavía no hay credenciales
        if (!string.IsNullOrEmpty(cfg.AdminUsername))
            return Results.Redirect("/login.html");

        // Mientras no hay administrador, el primero que llegue lo crea: solo desde la consola
        // de este PC, no desde cualquier equipo de la red ni desde un puesto o sesión remota.
        if (!IsConsoleLocal(ctx))
        {
            Logger.Warning($"[Auth] Intento de configuración inicial rechazado desde {ctx.Connection.RemoteIpAddress}.");
            return Results.Redirect("/setup.html?error=remote");
        }

        var form     = await ctx.Request.ReadFormAsync();
        var username = form["username"].ToString().Trim();
        var password = form["password"].ToString();

        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrWhiteSpace(password))
            return Results.Redirect("/setup.html?error=1");
        if (password.Length < 8)
            return Results.Redirect("/setup.html?error=short");

        AuthService.SetCredentials(cfg, username, password);
        Logger.Log($"[Auth] Credenciales configuradas para '{username}'.");
        return Results.Redirect("/login.html?setup=1");
    });

    app.MapPost("/logout", (HttpContext ctx) =>
    {
        AuthService.ClearAuthCookie(ctx.Response);
        return Results.Redirect("/login.html");
    });

    // ── OpenAPI / Scalar ──────────────────────────────────────────────────────
    app.MapOpenApi();
    app.MapScalarApiReference(opt =>
    {
        opt.Title             = "OpenStreamMS";
        opt.Theme             = ScalarTheme.Purple;
        opt.DefaultHttpClient = new(ScalarTarget.CSharp, ScalarClient.HttpClient);
    });

    // ── Session API ───────────────────────────────────────────────────────────
    app.MapSessionApi();

    // ── Seats API (puestos locales) ───────────────────────────────────────────
    app.MapSeatApi();

    // ── Sesiones compuestas (varias sesiones en un mismo stream) ──────────────
    app.MapCompositeApi();
    app.MapHudApi();

    // ── Extensiones (GitHub: componentes, ganchos, apps y pestañas) ──────────
    app.MapExtensionApi();
    app.Services.GetRequiredService<OpenStreamMS.Services.Extensions.ExtensionManager>().DetectAllInBackground();

    // ── Multi-RDP API (si el equipo admite varias sesiones a la vez) ──
    app.MapRdpWrapperApi();

    // ── Control de contenido (webs y apps bloqueadas) ──
    app.MapBlockApi();

    // ── Drivers (ViGEmBus, HidHide) API ───────────────────────────────────────
    app.MapDriverApis();

    // ── Power API ─────────────────────────────────────────────────────────────
    app.MapPowerApi();

    // ── Ajustes globales (nivel de log) y datos de red ───────────────────────
    app.MapSettingsApi();
    app.MapUpdateApi();

    // ── Paquete de diagnóstico (.zip para depurar un equipo) ─────────────────
    app.MapDiagnosticsApi();

    // ── Uso del equipo y de cada sesión (solo se mide mientras el panel lo consulta) ──
    app.MapGet("/api/metrics", (OpenStreamMS.Services.Metrics.SystemMetrics m) => TypedResults.Ok(m.Get()))
       .WithTags("Metrics");

    Logger.Log($"[Service] Web disponible en http://localhost:{config.ApiPort}");
    Logger.Log($"[Service] API docs en http://localhost:{config.ApiPort}/scalar/v1");

    await app.RunAsync();
}

// ── tray runner ──────────────────────────────────────────────────────────────

static void RunTray(bool showWindow = false)
{
    // Ajuste "Icono en la bandeja" (panel → Ajustes): en una sesión de stream o un puesto donde no
    // debe verse, al iniciar sesión no se arranca. En la consola sí: sin icono, presenta los puestos.
    if (!showWindow && !TrayApp.IconWanted() &&
        !OpenStreamMS.Core.Helpers.LocalCaller.IsInConsoleSession(Environment.ProcessId))
        return;

    using var mutex = new Mutex(true, "OpenStreamMS_Tray", out var isNew);
    if (!isNew)
    {
        // Ya hay icono en esta sesión: que abra él la ventana.
        if (showWindow && EventWaitHandle.TryOpenExisting(TrayApp.ShowWindowEvent, out var show))
            using (show) show.Set();
        return;
    }

    // WebView2 (la ventana del panel) solo funciona en un hilo STA. Con top-level statements el
    // hilo principal es MTA y CoreWebView2Environment fallaba con RPC_E_CHANGED_MODE: la ventana
    // nunca se abría y el panel acababa en el navegador. La bandeja corre en su propio hilo STA;
    // el mutex se queda en este hilo, que espera a que termine.
    var ui = new Thread(() =>
    {
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        using var tray = new TrayApp($"http://localhost:{ServiceConfig.ReadApiPort()}", showWindow);
        Application.Run(tray);
    }) { Name = "TrayUI" };
    ui.SetApartmentState(ApartmentState.STA);
    ui.Start();
    ui.Join();
}

static void RunHud()
{
    // Uno por sesión de Windows. Global y con el número de la sesión: el servicio lo busca para
    // saber si ya hay HUD y no lanzar otro.
    using var mutex = new Mutex(true,
        OpenStreamMS.Core.Api.StreamSessionService.HudMutexName((uint)System.Diagnostics.Process.GetCurrentProcess().SessionId),
        out var isNew);
    if (!isNew) return;
    var ui = new Thread(() =>
    {
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        using var hud = new OpenStreamMS.Services.Hud.HudWindow($"http://127.0.0.1:{ServiceConfig.ReadApiPort()}");
        Application.Run(hud);
    }) { Name = "HudUI" };
    ui.SetApartmentState(ApartmentState.STA);
    ui.Start();
    ui.Join();
}

// ── Rutas públicas (sin autenticación) ───────────────────────────────────────

// /ext/…: pestañas de extensiones. No usan la cookie (el iframe está aislado); las protege
// un token aleatorio en la ruta que solo da el panel autenticado (ExtensionManager.ResolvePanelFile).
static bool IsPublicPath(string path) => path.StartsWith("/ext/", StringComparison.Ordinal) || path.ToLowerInvariant() is
    "/login" or "/login.html" or "/setup" or "/setup.html" or "/style.css" or "/proxy.pac" or
    "/hud.html" or "/hud.js" or "/hud.css" or
    "/app.js" or "/seats.js" or "/i18n.js" or "/ui-messages.js" or "/theme.js" or "/favicon.svg" or "/favicon.ico" or
    "/locales/bg.json" or "/locales/cs.json" or "/locales/de.json" or "/locales/en.json" or
    "/locales/en_gb.json" or "/locales/en_us.json" or "/locales/es.json" or "/locales/fr.json" or
    "/locales/hu.json" or "/locales/it.json" or "/locales/ja.json" or "/locales/ko.json" or
    "/locales/pl.json" or "/locales/pt.json" or "/locales/pt_br.json" or "/locales/ru.json" or
    "/locales/sv.json" or "/locales/tr.json" or "/locales/uk.json" or "/locales/vi.json" or
    "/locales/zh.json" or "/locales/zh_tw.json";

// ── Llamadas locales ─────────────────────────────────────────────────────────

/// <summary>Cabecera que pone el icono de bandeja. Una web no puede añadirla a una petición a otro sitio.</summary>
static bool IsTrayRequest(HttpContext ctx)
{
    if (!ctx.Request.Headers.ContainsKey(TrayApp.LocalHeader)) return false;
    var segments = (ctx.Request.Path.Value ?? "").Trim('/').ToLowerInvariant().Split('/');
    // GET /api/sessions  ·  GET /api/sessions/pairings (aviso de emparejamiento)  ·  GET /api/seats
    // POST /api/sessions/{id}/start|stop  ·  POST /api/seats/{id}/start|stop
    return segments is ["api", "sessions"] or ["api", "sessions", "pairings"] or ["api", "seats"]
        ? HttpMethods.IsGet(ctx.Request.Method)
        : HttpMethods.IsPost(ctx.Request.Method) &&
          segments is ["api", "sessions" or "seats", var id, "start" or "stop"] && Guid.TryParse(id, out _);
}

/// <summary>
/// La petición la hace un proceso de la sesión de la consola física, hacia localhost (el
/// nombre del Host descarta el DNS rebinding: una web que resuelva su dominio a 127.0.0.1).
/// </summary>
static bool IsConsoleLocal(HttpContext ctx)
{
    var host = ctx.Request.Host.Host.ToLowerInvariant();
    if (host is not ("localhost" or "127.0.0.1" or "[::1]" or "::1")) return false;
    var conn = ctx.Connection;
    int pid = LocalCaller.TcpClientPid(conn.RemoteIpAddress, conn.RemotePort, conn.LocalPort);
    return pid > 0 && LocalCaller.IsInConsoleSession(pid);
}

/// <summary>
/// POST /api/composites/{id}/steam/open|close hecho a localhost por un proceso que corre en la
/// sesión de Windows de esa compuesta en marcha (donde está su Sunshine).
/// </summary>
static bool IsCompositeSteamRequest(HttpContext ctx)
{
    if (!HttpMethods.IsPost(ctx.Request.Method)) return false;
    var segments = (ctx.Request.Path.Value ?? "").Trim('/').ToLowerInvariant().Split('/');
    if (segments is not ["api", "composites", var id, "steam", "open" or "close"] || !Guid.TryParse(id, out var compositeId))
        return false;
    var host = ctx.Request.Host.Host.ToLowerInvariant();
    if (host is not ("localhost" or "127.0.0.1" or "[::1]" or "::1")) return false;
    var conn = ctx.Connection;
    int pid = LocalCaller.TcpClientPid(conn.RemoteIpAddress, conn.RemotePort, conn.LocalPort);
    if (pid <= 0 || LocalCaller.SessionOf(pid) is not { } windowsSession) return false;
    return ctx.RequestServices.GetRequiredService<StreamSessionService>().IsCompositeWindowsSession(compositeId, windowsSession);
}

/// <summary>
/// GET /api/hud o POST /api/hud/power/… hecho a localhost por un proceso (el WebView2 del HUD, o
/// las apps Reboot / Power Off de Moonlight) de la sesión de Windows de una sesión en marcha.
/// Devuelve esa sesión de Windows. Apagar además exige que esa sesión tenga AllowPower.
/// </summary>
static bool IsHudRequest(HttpContext ctx, out uint windowsSession)
{
    windowsSession = 0;
    var path = (ctx.Request.Path.Value ?? "").TrimEnd('/').ToLowerInvariant();
    const string keyboardPrefix = "/api/hud/keyboard/";   // + id de la sesión que recibe el teclado
    bool allowed = HttpMethods.IsGet(ctx.Request.Method)
        ? path == "/api/hud"
        : HttpMethods.IsPost(ctx.Request.Method) &&
          (path is "/api/hud/power/restart" or "/api/hud/power/shutdown" or "/api/hud/power/cancel" or "/api/hud/session/restart" ||
           path.StartsWith(keyboardPrefix, StringComparison.Ordinal) && Guid.TryParse(path[keyboardPrefix.Length..], out _));
    if (!allowed) return false;
    var host = ctx.Request.Host.Host.ToLowerInvariant();
    if (host is not ("localhost" or "127.0.0.1" or "[::1]" or "::1")) return false;
    var conn = ctx.Connection;
    int pid = LocalCaller.TcpClientPid(conn.RemoteIpAddress, conn.RemotePort, conn.LocalPort);
    if (pid <= 0 || LocalCaller.SessionOf(pid) is not { } ws) return false;
    if (!ctx.RequestServices.GetRequiredService<StreamSessionService>().IsRunningWindowsSession(ws)) return false;
    windowsSession = ws;
    return true;
}

/// <summary>Petición lanzada por un navegador desde una página de otro sitio.</summary>
static bool IsCrossSite(HttpRequest req)
{
    var origin = req.Headers.Origin.ToString();
    if (!string.IsNullOrEmpty(origin) && origin != "null")
        return !Uri.TryCreate(origin, UriKind.Absolute, out var o) ||
               !string.Equals(o.Authority, req.Host.Value, StringComparison.OrdinalIgnoreCase);
    if (origin == "null") return true;
    return req.Headers["Sec-Fetch-Site"].ToString() is "cross-site" or "same-site";
}

// ── helpers CLI ───────────────────────────────────────────────────────────────

static void Install(bool silent = false)
{
    RequireAdmin();

    var exePath = Environment.ProcessPath
        ?? throw new InvalidOperationException("Could not get executable path.");

    var configPath = Path.Combine(Path.GetDirectoryName(exePath)!, "service.config.json");

    if (!silent)
    {
        Console.WriteLine($"[Install] Executable : {exePath}");
        Console.WriteLine($"[Install] Config      : {configPath}");
        Console.WriteLine();
    }

    RunSc($"create \"{ServiceName}\" binPath= \"{exePath} --run\" start= auto DisplayName= \"{ServiceDisplay}\"");
    RunSc($"description \"{ServiceName}\" \"{ServiceDesc}\"");

    // El servicio la vuelve a poner al arrancar; aquí, por si no llega a arrancar.
    var svcConfig = ServiceConfig.Load();
    var access    = PanelNetworkAccess.Normalize(svcConfig.PanelAccess);
    bool firewall = PanelNetworkAccess.ApplyFirewallRule(access, svcConfig.ApiPort);
    if (!silent)
        Console.WriteLine(!firewall ? $"[Install] WARNING: could not add the firewall rule for port {svcConfig.ApiPort} (TCP)."
                        : access == PanelNetworkAccess.ThisPc ? "[Install] Dashboard reachable from this PC only; no firewall rule added."
                        : $"[Install] Firewall rule added for port {svcConfig.ApiPort} (TCP, dashboard access: {access}).");

    // Drivers de mando: ViGEmBus (mando virtual) y HidHide (aislamiento por sesión)
    foreach (NefariusDriverManager driver in new NefariusDriverManager[] { new ViGEmBusManager(), new HidHideManager() })
    {
        driver.EnsureInstalled();
        var st = driver.GetStatus();
        Console.WriteLine(st.Installed
            ? $"[Install] {driver.Name} installed ({st.InstalledVersion ?? "unknown version"}){(st.RebootRequired ? "; requires Windows reboot" : "")}."
            : $"[Install] WARNING: could not install {driver.Name}; can be installed from the web dashboard.");
    }

    // El asistente de instalación antiguo dejaba su propia entrada en "Aplicaciones": ahora solo
    // existe la del instalador (Inno Setup), que es el que desinstala.
    Registry.LocalMachine.DeleteSubKeyTree(
        @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\OpenStreamMS", throwOnMissingSubKey: false);

    // Registrar icono de bandeja en inicio automático (todos los usuarios)
    const string RunKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run";
    using (var key = Registry.LocalMachine.OpenSubKey(RunKey, writable: true))
    {
        key?.SetValue("OpenStreamMSTray", $"\"{exePath}\" --tray");
        Console.WriteLine("[Install] Tray icon registered for auto-start.");
    }
    Console.WriteLine();

    if (!silent)
    {
        if (!File.Exists(configPath))
        {
            Console.WriteLine("[Install] WARNING: service.config.json not found.");
            Console.WriteLine($"[Install]          A default one will be created at {configPath} when the service starts.");
            Console.WriteLine();
        }
        else
        {
            Console.WriteLine("[Install] service.config.json found.");
        }

        Console.Write("[Install] Start the service now? (Y/n): ");
        var answer = Console.ReadLine()?.Trim().ToUpperInvariant();
        if (answer is "" or "Y" or "S")
        {
            RunSc($"start \"{ServiceName}\"");
            Console.WriteLine("[Install] Service started.");
        }
        else
        {
            Console.WriteLine($"[Install] You can start it later with:  sc start {ServiceName}");
        }

        Console.WriteLine("[Install] Installation complete.");
    }
}

static void Uninstall(bool silent = false)
{
    RequireAdmin();
    if (!silent) Console.WriteLine("[Uninstall] Stopping service...");
    RunSc($"stop \"{ServiceName}\"");
    Thread.Sleep(2000);
    if (!silent) Console.WriteLine("[Uninstall] Deleting service...");
    RunSc($"delete \"{ServiceName}\"");
    if (!silent) Console.WriteLine("[Uninstall] Service deleted.");

    PanelNetworkAccess.RemoveFirewallRule();
    // Session rules ("OpenStreamMS - Sunshine <name> ..."): netsh doesn't support wildcards.
    RunProcess("powershell.exe", "-NoProfile -NonInteractive -Command \"Get-NetFirewallRule -DisplayName 'OpenStreamMS - Sunshine *' " +
                                 "-ErrorAction SilentlyContinue | Remove-NetFirewallRule -ErrorAction SilentlyContinue\"");
    if (!silent) Console.WriteLine("[Uninstall] API and session firewall rules removed.");

    // Without the service no one would maintain them: gamepads would stay hidden from other sessions
    OpenStreamMS.Services.Gamepad.GamepadSessionIsolation.ClearJails();
    OpenStreamMS.Services.Gamepad.SteamXboxFilter.RestoreSaved();
    if (!silent) Console.WriteLine("[Uninstall] Per-session gamepad isolation removed from HidHide; Steam's steamxbox filter restored.");

    // What seats change in the system while on, in case the service stopped without cleanup, and the shutdown right removed from Users group.
    OpenStreamMS.Services.Seats.UsbCapture.RestoreAll();
    OpenStreamMS.Services.Seats.ConsoleLockGuard.Release();
    OpenStreamMS.Core.Helpers.ShutdownRight.Restore();
    OpenStreamMS.Core.Helpers.SingleSessionPerUser.RestoreSaved();
    if (!silent) Console.WriteLine("[Uninstall] Seat keyboards/mice, console lock guard, shutdown right and single session per user restored.");

    const string RunKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run";
    using var key = Registry.LocalMachine.OpenSubKey(RunKey, writable: true);
    key?.DeleteValue("OpenStreamMSTray", throwOnMissingValue: false);
    if (!silent) Console.WriteLine("[Uninstall] Tray icon removed from auto-start.");
}

static void RemoveDependencies()
{
    // Multi-RDP: OpenStreamMS no lo instala, así que tampoco lo quita (sería del usuario).

    foreach (NefariusDriverManager driver in new NefariusDriverManager[] { new ViGEmBusManager(), new HidHideManager() })
    {
        try
        {
            driver.UninstallAsync().GetAwaiter().GetResult();
            Console.WriteLine($"[Uninstall] {driver.Name} uninstalled.");
        }
        catch (Exception ex) { Console.WriteLine($"[Uninstall] {driver.Name}: {ex.Message}"); }
    }
}

static void RunProcess(string exe, string args)
{
    using var p = Process.Start(new ProcessStartInfo(exe, args) { UseShellExecute = false, CreateNoWindow = true })!;
    p.WaitForExit(120_000);
}

static void RunSc(string scArgs)
{
    var psi = new ProcessStartInfo("sc.exe", scArgs)
    {
        UseShellExecute        = false,
        RedirectStandardOutput = true,
        RedirectStandardError  = true,
        CreateNoWindow         = true,
    };
    using var p = Process.Start(psi)!;
    // Leer la salida mientras corre: si nadie vacía la tubería y se llena, el proceso no termina.
    var outTask = p.StandardOutput.ReadToEndAsync();
    var errTask = p.StandardError.ReadToEndAsync();
    if (!p.WaitForExit(60_000)) { try { p.Kill(true); } catch { } }
    Task.WaitAll([outTask, errTask], 2_000);
    var out_ = outTask.IsCompletedSuccessfully ? outTask.Result.Trim() : "";
    var err_ = errTask.IsCompletedSuccessfully ? errTask.Result.Trim() : "";
    if (!string.IsNullOrEmpty(out_)) Console.WriteLine(out_);
    if (!string.IsNullOrEmpty(err_)) Console.WriteLine(err_);
}

static void RequireAdmin()
{
    using var id = WindowsIdentity.GetCurrent();
    if (!new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator))
    {
        Console.Error.WriteLine("ERROR: Esta operación requiere permisos de administrador.");
        Console.Error.WriteLine("       Ejecuta el .exe con 'Ejecutar como administrador'.");
        Environment.Exit(1);
    }
}

static void AttachParentConsole()
{
    // Attach to the parent process console (cmd/PowerShell) if one exists.
    // Fails silently when launched without a console (tray, service, double-click).
    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    static extern bool AttachConsole(int dwProcessId);
    AttachConsole(-1 /* ATTACH_PARENT_PROCESS */);
}

static void PrintHelp()
{
    Console.WriteLine($"""
        OpenStreamMS — Game Streaming Service

        Uso:
          OpenStreamMS.exe --run               Ejecutar el servicio con web y API REST
          OpenStreamMS.exe --install           Instalar y registrar el servicio de Windows
          OpenStreamMS.exe --uninstall         Detener y eliminar el servicio de Windows
          OpenStreamMS.exe --remove-deps       Desinstalar ViGEmBus y HidHide
          OpenStreamMS.exe --purge-data        Borrar los datos fuera de la carpeta del programa
                                               (ProgramData, usuarios osms-, perfiles de stream, temporales)
          OpenStreamMS.exe --tray              Mostrar icono en la bandeja del sistema
          OpenStreamMS.exe --open              Abrir el panel en su ventana (y la bandeja)
          OpenStreamMS.exe --diagnostics [salida.zip] [--days N]
                                               Generar el paquete de diagnóstico (por defecto
                                               en el escritorio, eventos de 3 días)
          OpenStreamMS.exe --seat-agent <pipe> [--output \\.\DISPLAYn] [--no-audio] [--exclusive]
                                               Ejecutar agente de puesto en la sesión
          OpenStreamMS.exe --seat-host <pipe>  Ejecutar presentador de puesto en la consola
          OpenStreamMS.exe --help              Mostrar esta ayuda

        Interfaz web:
          http://localhost:<ApiPort>/          Panel de control (requiere login)
          http://localhost:<ApiPort>/scalar/v1 Documentación API interactiva

        Configuración (service.config.json):
          SunshineExePath  — ruta a sunshine.exe (relativa o absoluta)
          RdpBackground    — true para ocultar la ventana RDP (producción)
          ApiPort          — puerto del servidor web/API (defecto: 5000)
          PanelAccess      — desde dónde se abre el panel: local (solo este PC), lan (defecto) o any
                             (también en el panel: Más → Ajustes → Red)
          AdminUsername    — usuario del panel web (se configura en el primer arranque)
          LogLevel         — Error (defecto), Warning, Info u Off (también en el panel: Más → Ajustes)
        """);
}
