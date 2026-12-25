using OpenStreamMS.Services.Blocking;

namespace OpenStreamMS.Core.Api;

/// <param name="Enabled">Interruptor general del bloqueo de webs.</param>
/// <param name="Domains">Lista completa de dominios a bloquear.</param>
public record BlockSitesRequest(bool Enabled, List<string>? Domains);

/// <param name="Apps">Lista completa de ejecutables bloqueados (p. ej. "chrome.exe").</param>
public record BlockAppsRequest(List<string>? Apps);

/// <summary>Control de contenido: webs bloqueadas (hosts) y apps bloqueadas (IFEO).</summary>
public static class BlockEndpoints
{
    public static IEndpointRouteBuilder MapBlockApi(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/block").WithTags("Control");

        group.MapGet("/status", () => Results.Ok(ContentBlocker.Status()))
             .WithName("GetBlockStatus")
             .WithSummary("Lista de webs y apps bloqueadas en este PC.");

        group.MapPut("/sites", SaveSites)
             .WithName("SaveBlockedSites")
             .WithSummary("Sustituye la lista de webs bloqueadas y el interruptor general.");

        group.MapPut("/apps", SaveApps)
             .WithName("SaveBlockedApps")
             .WithSummary("Sustituye la lista de aplicaciones bloqueadas.");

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
}
