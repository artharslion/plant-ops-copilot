using System.Security.Claims;
using PlantOps.Application.Assets;
using PlantOps.Application.Proactive;

namespace PlantOps.Api;

public static class ProactiveEndpoints
{
    public static void MapProactive(this WebApplication app)
    {
        static Actor Actor(HttpContext context) => new(context.User.FindFirstValue(ClaimTypes.NameIdentifier)!, context.TraceIdentifier);

        var api = app.MapGroup("/api/v1/proactive").RequireAuthorization();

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

        var settings = app.MapGroup("/api/v1/settings/proactive")
            .RequireAuthorization(policy => policy.RequireRole("Admin"));

        settings.MapGet("", (HttpContext context, IProactiveInvestigationService service, Guid plantId) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            return service.GetPolicyAsync(Actor(context), plantId, context.RequestAborted);
        });

        settings.MapPut("", (HttpContext context, IProactiveInvestigationService service, Guid plantId, ProactivePolicyInput input) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            return service.SavePolicyAsync(Actor(context), plantId, input, context.RequestAborted);
        });
    }
}
