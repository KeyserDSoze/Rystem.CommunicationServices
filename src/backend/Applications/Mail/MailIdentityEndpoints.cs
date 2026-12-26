using System.Text.Json.Serialization;
using Rystem.CommunicationServices.Applications.Administration;
using Rystem.CommunicationServices.Applications.Email;
using Rystem.CommunicationServices.Business.Mail.Authentication;
using Rystem.CommunicationServices.Business.Mail.Mailboxes;
using Rystem.CommunicationServices.Business.Mail.Users;
using Rystem.CommunicationServices.Domains.Mail.Authentication;

namespace Rystem.CommunicationServices.Applications.Mail;

/// <summary>Identity providers, linked identities and one-time codes of the signed-in organization's mail users
/// (009-FR-004, FR-005).</summary>
public static class MailIdentityEndpoints
{
    public static void MapMailIdentityEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/admin/mail").RequireAuthorization(AdminEndpoints.ReadyPolicy);
        group.MapGet("/identity-providers", ListProviders);
        group.MapPost("/identity-providers", CreateProvider).AddEndpointFilter(AdminEndpoints.ValidateCsrf);
        group.MapPost("/identity-providers/{id:guid}", UpdateProvider).AddEndpointFilter(AdminEndpoints.ValidateCsrf);
        group.MapPost("/identity-providers/{id:guid}/delete", DeleteProvider).AddEndpointFilter(AdminEndpoints.ValidateCsrf);
        group.MapPost("/identity-providers/{id:guid}/check", CheckProvider).AddEndpointFilter(AdminEndpoints.ValidateCsrf);
        group.MapPost("/users/{id:guid}/invitations", CreateInvitation).AddEndpointFilter(AdminEndpoints.ValidateCsrf);
        group.MapGet("/users/{id:guid}/identities", ListIdentities);
        group.MapPost("/users/{id:guid}/identities", Link).AddEndpointFilter(AdminEndpoints.ValidateCsrf);
        group.MapPost("/identities/{id:guid}/delete", Unlink).AddEndpointFilter(AdminEndpoints.ValidateCsrf);
    }

    private static async Task<IResult> ListProviders(HttpContext http, IMailIdentityDirectory directory, MailUserSettings page,
        CancellationToken ct)
    {
        var (outcome, providers) = await directory.ListProvidersAsync(TransportEndpoints.Actor(http), ct);
        return outcome == MailOutcome.Success ? Results.Ok(new
        {
            redirectUri = page.RedirectUri,
            userPageUrl = page.Origin is { } origin ? origin + "/user" : null,
            providers = providers.Select(x => new
            {
                id = x.Id, name = x.Settings.Name, issuer = x.Settings.Issuer, clientId = x.Settings.ClientId,
                audiences = x.Settings.Audiences, requiredScope = x.Settings.RequiredScope, algorithms = x.Settings.Algorithms,
                linkByEmail = x.Settings.LinkByEmail, enabled = x.Settings.Enabled
            })
        }) : MailAdminEndpoints.Failure(outcome);
    }

    private static async Task<IResult> CreateProvider(ProviderRequest request, HttpContext http, IMailIdentityDirectory directory,
        CancellationToken ct)
    {
        var (outcome, id) = await directory.CreateProviderAsync(TransportEndpoints.Actor(http), request.Settings(), ct);
        return MailAdminEndpoints.Created(outcome, id);
    }

    private static async Task<IResult> UpdateProvider(Guid id, ProviderRequest request, HttpContext http,
        IMailIdentityDirectory directory, CancellationToken ct) => MailAdminEndpoints.Done(
        await directory.UpdateProviderAsync(TransportEndpoints.Actor(http), id, request.Settings(), ct));

    private static async Task<IResult> DeleteProvider(Guid id, HttpContext http, IMailIdentityDirectory directory,
        CancellationToken ct) => MailAdminEndpoints.Done(await directory.DeleteProviderAsync(TransportEndpoints.Actor(http), id, ct));

    // Reads the provider's published configuration as a sign-in would, through the same guarded client.
    private static async Task<IResult> CheckProvider(Guid id, HttpContext http, IMailIdentityDirectory directory,
        IIdentityProviderClient client, CancellationToken ct)
    {
        var (outcome, providers) = await directory.ListProvidersAsync(TransportEndpoints.Actor(http), ct);
        if (outcome != MailOutcome.Success) return MailAdminEndpoints.Failure(outcome);
        if (providers.FirstOrDefault(x => x.Id == id) is not { } provider) return Results.NotFound();
        return Results.Ok(new { reachable = await client.DiscoverAsync(provider.Settings.Issuer, ct) is not null });
    }

    private static async Task<IResult> CreateInvitation(Guid id, HttpContext http, IMailIdentityDirectory directory,
        MailUserSettings page, CancellationToken ct)
    {
        if (page.PublicUrl is null) return AdminError.Result(StatusCodes.Status409Conflict, AdminError.FeatureDisabled);
        var (outcome, code, expires) = await directory.CreateInvitationAsync(TransportEndpoints.Actor(http), id, ct);
        return outcome == MailOutcome.Success
            ? Results.Json(new { code, expiresAt = expires, url = page.Origin + "/user" }, statusCode: StatusCodes.Status201Created)
            : MailAdminEndpoints.Failure(outcome);
    }

    private static async Task<IResult> ListIdentities(Guid id, HttpContext http, IMailIdentityDirectory directory, CancellationToken ct)
    {
        var (outcome, links) = await directory.ListLinksAsync(TransportEndpoints.Actor(http), id, ct);
        return outcome == MailOutcome.Success ? Results.Ok(new { identities = links }) : MailAdminEndpoints.Failure(outcome);
    }

    private static async Task<IResult> Link(Guid id, LinkRequest request, HttpContext http, IMailIdentityDirectory directory,
        CancellationToken ct)
    {
        if (request.ProviderId is not { } provider) return MailAdminEndpoints.Failure(MailOutcome.Invalid);
        var (outcome, link) = await directory.LinkAsync(TransportEndpoints.Actor(http), id, provider, request.Subject, ct);
        return MailAdminEndpoints.Created(outcome, link);
    }

    private static async Task<IResult> Unlink(Guid id, HttpContext http, IMailIdentityDirectory directory, CancellationToken ct) =>
        MailAdminEndpoints.Done(await directory.UnlinkAsync(TransportEndpoints.Actor(http), id, ct));

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public sealed record ProviderRequest(string? Name, string? Issuer, string? ClientId, string[]? Audiences, string? RequiredScope,
        string[]? Algorithms, bool? LinkByEmail, bool? Enabled)
    {
        internal IdentityProviderSettings? Settings() => LinkByEmail is { } email && Enabled is { } enabled
            ? new(Name!, Issuer!, ClientId, Audiences ?? [], RequiredScope, Algorithms ?? [], email, enabled) : null;
    }

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public sealed record LinkRequest(Guid? ProviderId, string? Subject);
}
