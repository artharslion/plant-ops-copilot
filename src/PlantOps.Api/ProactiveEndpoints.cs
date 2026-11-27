using System.Security.Claims;
using PlantOps.Application.Assets;
using PlantOps.Application.Proactive;

namespace PlantOps.Api;

public static class ProactiveEndpoints
{
    public static void MapProactive(this WebApplication app)
    {
        var api = app.MapGroup("/api/v1/proactive").RequireAuthorization();
        static Actor Actor(HttpContext context) => new(context.User.FindFirstValue(ClaimTypes.NameIdentifier)!, context.TraceIdentifier);

        api.MapGet("/candidates", (HttpContext context, IProactiveCandidateService service, Guid plantId, Guid? assetId, string? status, int? limit) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            return service.ListAsync(Actor(context), plantId, assetId, status, limit ?? 50, context.RequestAborted);
        });

        api.MapGet("/candidates/{id:guid}", (HttpContext context, IProactiveCandidateService service, Guid id) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            return service.GetAsync(Actor(context), id, context.RequestAborted);
        });
    }
}
