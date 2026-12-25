using System.Text;
using OpenStreamMS.Services.Blocking;

namespace OpenStreamMS.Core.Api;

/// <param name="Enabled">Interruptor general del bloqueo de webs.</param>
/// <param name="Domains">Lista completa de dominios a bloquear.</param>
public record BlockSitesRequest(bool Enabled, List<string>? Domains);

/// <param name="Apps">Lista completa de ejecutables bloqueados (p. ej. "chrome.exe").</param>
public record BlockAppsRequest(List<string>? Apps);

/// <param name="Scope">"seats" (solo puestos, la consola no se toca) o "all" (todo el equipo).</param>
public record BlockScopeRequest(string? Scope);

/// <summary>Control de contenido: webs bloqueadas y apps bloqueadas, solo en puestos o en todo el equipo.</summary>
public static class BlockEndpoints
{
    public static IEndpointRouteBuilder MapBlockApi(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/block").WithTags("Control");

        group.MapGet("/status", () => Results.Ok(ContentBlocker.Status()))
             .WithName("GetBlockStatus")
             .WithSummary("Lista de webs y apps bloqueadas y ámbito actual.");

        group.MapPut("/sites", SaveSites)
             .WithName("SaveBlockedSites")
             .WithSummary("Sustituye la lista de webs bloqueadas y el interruptor general.");

        group.MapPut("/apps", SaveApps)
             .WithName("SaveBlockedApps")
             .WithSummary("Sustituye la lista de aplicaciones bloqueadas.");

        group.MapPut("/scope", SaveScope)
             .WithName("SaveBlockScope")
             .WithSummary("Cambia si el bloqueo se aplica solo a los puestos o a todo el equipo.");

        // Público (sin login): los navegadores de los puestos lo piden como PAC automático.
        app.MapGet("/proxy.pac", (HttpContext ctx) =>
            {
                ctx.Response.Headers.CacheControl = "no-store";
                return Results.Text(ContentBlocker.BuildPacScript(), "application/x-ns-proxy-autoconfig", Encoding.UTF8);
            })
           .WithName("GetBlockProxyPac")
           .WithSummary("Script PAC con los dominios bloqueados en los puestos.");

        return app;
    }

    private static IResult SaveSites(BlockSitesRequest req)
    {
        try { return Results.Ok(ContentBlocker.SaveSites(req.Enabled, req.Domains)); }
        catch (ArgumentException ex) { return Results.BadRequest(ex.Message); }
        catch (Exception ex) { return Results.Problem(ex.Message); }
    }

    private static IResult SaveApps(BlockAppsRequest req)
    {
        try { return Results.Ok(ContentBlocker.SaveApps(req.Apps)); }
        catch (ArgumentException ex) { return Results.BadRequest(ex.Message); }
        catch (Exception ex) { return Results.Problem(ex.Message); }
    }

    private static IResult SaveScope(BlockScopeRequest req)
    {
        try { return Results.Ok(ContentBlocker.SaveScope(req.Scope)); }
        catch (ArgumentException ex) { return Results.BadRequest(ex.Message); }
        catch (Exception ex) { return Results.Problem(ex.Message); }
    }
}
