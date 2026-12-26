using System.Globalization;
using System.Security.Claims;
using Rystem.CommunicationServices.Applications.Administration;
using Rystem.CommunicationServices.Business.Administration;
using Rystem.CommunicationServices.Business.Marketplace;

namespace Rystem.CommunicationServices.Applications.Marketplace;

/// <summary>An organization's own subscription, and every subscription for the platform operator (013-AC-15).</summary>
public static class MarketplaceViewEndpoints
{
    public static void MapMarketplaceViews(this WebApplication app)
    {
        app.MapGet("/api/admin/marketplace/subscription", Mine).RequireAuthorization(AdminEndpoints.ReadyPolicy);
        app.MapGet("/api/admin/marketplace/subscriptions", All).RequireAuthorization(AdminEndpoints.PlatformPolicy);
    }

    private static async Task<IResult> Mine(HttpContext http, IMarketplaceViewStore store, CancellationToken ct) =>
        await store.FindAsync(Guid.Parse(http.User.FindFirstValue(AdminAuthentication.TenantClaim)!), ct) is { } view
            ? Results.Ok(view) : Results.NotFound();

    private static async Task<IResult> All(HttpContext http, IMarketplaceViewStore store, CancellationToken ct)
    {
        var actor = new MembershipActor(
            Guid.Parse(http.User.FindFirstValue(AdminAuthentication.TenantClaim)!),
            Guid.Parse(http.User.FindFirstValue(ClaimTypes.NameIdentifier)!),
            long.Parse(http.User.FindFirstValue(AdminAuthentication.VersionClaim)!, CultureInfo.InvariantCulture));
        return await store.OverviewAsync(actor, ct) is { } json
            ? Results.Text(json, "application/json") : Results.Forbid();
    }
}
