using System.Text.Json.Serialization;
using Rystem.CommunicationServices.Applications.Administration;
using Rystem.CommunicationServices.Applications.Email;
using Rystem.CommunicationServices.Business.Mail.Mailboxes;
using Rystem.CommunicationServices.Domains.Mail.Authentication;

namespace Rystem.CommunicationServices.Applications.Mail;

/// <summary>Mailboxes, aliases, users and receiving domains of the signed-in organization (008). Nothing here returns
/// message content, subjects or who wrote.</summary>
public static class MailAdminEndpoints
{
    public static void MapMailAdminEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/admin/mail").RequireAuthorization(AdminEndpoints.ReadyPolicy);
        group.MapGet("/domains", ListDomains);
        group.MapPost("/domains/{id:guid}/enable", Enable).AddEndpointFilter(AdminEndpoints.ValidateCsrf);
        group.MapPost("/domains/{id:guid}/check", Check).AddEndpointFilter(AdminEndpoints.ValidateCsrf);
        group.MapPost("/domains/{id:guid}/disable", Disable).AddEndpointFilter(AdminEndpoints.ValidateCsrf);
        group.MapPost("/domains/{id:guid}/catch-all", CatchAll).AddEndpointFilter(AdminEndpoints.ValidateCsrf);
        group.MapGet("/mailboxes", ListMailboxes);
        group.MapGet("/mailboxes/{id:guid}", ReadMailbox);
        group.MapPost("/mailboxes", CreateMailbox).AddEndpointFilter(AdminEndpoints.ValidateCsrf);
        group.MapPost("/mailboxes/{id:guid}", UpdateMailbox).AddEndpointFilter(AdminEndpoints.ValidateCsrf);
        group.MapPost("/mailboxes/{id:guid}/delete", DeleteMailbox).AddEndpointFilter(AdminEndpoints.ValidateCsrf);
        group.MapPost("/mailboxes/{id:guid}/access", SetAccess).AddEndpointFilter(AdminEndpoints.ValidateCsrf);
        group.MapGet("/aliases", ListAliases);
        group.MapPost("/aliases", CreateAlias).AddEndpointFilter(AdminEndpoints.ValidateCsrf);
        group.MapPost("/aliases/{id:guid}", UpdateAlias).AddEndpointFilter(AdminEndpoints.ValidateCsrf);
        group.MapPost("/aliases/{id:guid}/delete", DeleteAlias).AddEndpointFilter(AdminEndpoints.ValidateCsrf);
        group.MapGet("/users", ListUsers);
        group.MapPost("/users", CreateUser).AddEndpointFilter(AdminEndpoints.ValidateCsrf);
        group.MapPost("/users/{id:guid}", UpdateUser).AddEndpointFilter(AdminEndpoints.ValidateCsrf);
        group.MapGet("/users/{id:guid}/app-passwords", ListAppPasswords);
        group.MapPost("/users/{id:guid}/app-passwords", CreateAppPassword).AddEndpointFilter(AdminEndpoints.ValidateCsrf);
        group.MapPost("/app-passwords/{id:guid}/revoke", RevokeAppPassword).AddEndpointFilter(AdminEndpoints.ValidateCsrf);
        group.MapGet("/connection", Connection);
        group.MapGet("/settings", ReadSettings);
        group.MapPost("/settings", SaveSettings).AddEndpointFilter(AdminEndpoints.ValidateCsrf);
    }

    private static async Task<IResult> ListDomains(Guid? serviceId, HttpContext http, IMailDirectory directory, MailHostSettings host,
        CancellationToken ct)
    {
        var (outcome, domains) = await directory.ListDomainsAsync(TransportEndpoints.Actor(http), ct, serviceId);
        return outcome == MailOutcome.Success ? Results.Ok(new
        {
            mxHost = host.MxHostName,
            domains = domains.Select(x => new
            {
                domainId = x.DomainId, name = x.Name, verified = x.Verified,
                state = x.State switch { InboundState.Active => "active", InboundState.PendingMx => "pending_mx", _ => "disabled" },
                postmasterMailboxId = x.PostmasterMailboxId, catchAllMailboxId = x.CatchAllMailboxId, mxCheckedAt = x.MxCheckedAt,
                serviceId = x.ServiceId
            })
        }) : Failure(outcome);
    }

    private static async Task<IResult> Enable(Guid id, EnableRequest request, HttpContext http, IMailDirectory directory,
        MailHostSettings host, CancellationToken ct)
    {
        if (host.MxHostName is null) return AdminError.Result(StatusCodes.Status409Conflict, AdminError.MailHostMissing);
        if (request.PostmasterMailboxId is not { } postmaster)
            return AdminError.Result(StatusCodes.Status400BadRequest, AdminError.MailPostmasterRequired);
        return Done(await directory.EnableDomainAsync(TransportEndpoints.Actor(http), id, postmaster, ct));
    }

    private static async Task<IResult> Check(Guid id, HttpContext http, MailDomainActivation activation, MailHostSettings host,
        CancellationToken ct) => host.MxHostName is null
        ? AdminError.Result(StatusCodes.Status409Conflict, AdminError.MailHostMissing)
        : Done(await activation.CheckAsync(TransportEndpoints.Actor(http), id, ct));

    private static async Task<IResult> Disable(Guid id, HttpContext http, IMailDirectory directory, CancellationToken ct) =>
        Done(await directory.DisableDomainAsync(TransportEndpoints.Actor(http), id, ct));

    private static async Task<IResult> CatchAll(Guid id, CatchAllRequest request, HttpContext http, IMailDirectory directory,
        CancellationToken ct) => Done(await directory.SetCatchAllAsync(TransportEndpoints.Actor(http), id, request.MailboxId, ct));

    private static async Task<IResult> ListMailboxes(Guid? serviceId, HttpContext http, IMailDirectory directory, CancellationToken ct)
    {
        var (outcome, mailboxes) = await directory.ListMailboxesAsync(TransportEndpoints.Actor(http), ct, serviceId);
        return outcome == MailOutcome.Success ? Results.Ok(new { mailboxes = mailboxes.Select(View) }) : Failure(outcome);
    }

    private static async Task<IResult> ReadMailbox(Guid id, HttpContext http, IMailDirectory directory, CancellationToken ct)
    {
        var (outcome, detail) = await directory.ReadMailboxAsync(TransportEndpoints.Actor(http), id, ct);
        return outcome == MailOutcome.Success && detail is not null ? Results.Ok(new
        {
            mailbox = View(detail.Mailbox),
            grants = detail.Grants.Select(x => new { userId = x.PrincipalId, read = x.Read, write = x.Write, sendAs = x.SendAs }),
            folders = detail.Folders,
            recent = detail.Recent
        }) : Failure(outcome);
    }

    private static async Task<IResult> CreateMailbox(MailboxRequest request, HttpContext http, IMailDirectory directory, CancellationToken ct)
    {
        MailboxKind? kind = request.Kind switch { "user" => MailboxKind.User, "shared" => MailboxKind.Shared, _ => null };
        if (kind is null || request.DomainId is not { } domain) return Failure(MailOutcome.Invalid);
        var (outcome, id) = await directory.CreateMailboxAsync(TransportEndpoints.Actor(http), new(domain, request.LocalPart,
            kind.Value, request.DisplayName, request.OwnerUserId, request.QuotaBytes, request.ReuseDeletedAddress ?? false), ct);
        return Created(outcome, id);
    }

    private static async Task<IResult> UpdateMailbox(Guid id, MailboxUpdateRequest request, HttpContext http, IMailDirectory directory,
        CancellationToken ct) => request is { Enabled: { } enabled, Hold: { } hold, QuotaBytes: { } bytes, QuotaMessages: { } messages }
        ? Done(await directory.UpdateMailboxAsync(TransportEndpoints.Actor(http), id,
            new(request.DisplayName, enabled, hold, bytes, messages, request.RetentionDays, request.OwnerUserId), ct))
        : Failure(MailOutcome.Invalid);

    private static async Task<IResult> DeleteMailbox(Guid id, HttpContext http, IMailDirectory directory, CancellationToken ct) =>
        Done(await directory.DeleteMailboxAsync(TransportEndpoints.Actor(http), id, ct));

    private static async Task<IResult> SetAccess(Guid id, AccessRequest request, HttpContext http, IMailDirectory directory,
        CancellationToken ct)
    {
        if (request is not { UserId: { } user, Read: { } read, Write: { } write, SendAs: { } send }) return Failure(MailOutcome.Invalid);
        var rights = (read ? MailRights.Read : 0) | (write ? MailRights.Write : 0) | (send ? MailRights.SendAs : 0);
        return Done(await directory.SetGrantAsync(TransportEndpoints.Actor(http), id, user, rights, ct));
    }

    private static async Task<IResult> ListAliases(Guid? serviceId, HttpContext http, IMailDirectory directory, CancellationToken ct)
    {
        var (outcome, aliases) = await directory.ListAliasesAsync(TransportEndpoints.Actor(http), ct, serviceId);
        return outcome == MailOutcome.Success ? Results.Ok(new { aliases }) : Failure(outcome);
    }

    private static async Task<IResult> CreateAlias(AliasRequest request, HttpContext http, IMailDirectory directory, CancellationToken ct)
    {
        if (request.DomainId is not { } domain || request.MailboxIds is null) return Failure(MailOutcome.Invalid);
        var (outcome, id) = await directory.CreateAliasAsync(TransportEndpoints.Actor(http),
            new(domain, request.LocalPart, request.MailboxIds, request.ReuseDeletedAddress ?? false), ct);
        return Created(outcome, id);
    }

    private static async Task<IResult> UpdateAlias(Guid id, AliasUpdateRequest request, HttpContext http, IMailDirectory directory,
        CancellationToken ct) => request is { Enabled: { } enabled, MailboxIds: { } mailboxes }
        ? Done(await directory.UpdateAliasAsync(TransportEndpoints.Actor(http), id, enabled, mailboxes, ct))
        : Failure(MailOutcome.Invalid);

    private static async Task<IResult> DeleteAlias(Guid id, HttpContext http, IMailDirectory directory, CancellationToken ct) =>
        Done(await directory.DeleteAliasAsync(TransportEndpoints.Actor(http), id, ct));

    private static async Task<IResult> ListUsers(HttpContext http, IMailDirectory directory, CancellationToken ct)
    {
        var (outcome, users) = await directory.ListPrincipalsAsync(TransportEndpoints.Actor(http), ct);
        return outcome == MailOutcome.Success ? Results.Ok(new { users }) : Failure(outcome);
    }

    private static async Task<IResult> CreateUser(UserRequest request, HttpContext http, IMailDirectory directory, CancellationToken ct)
    {
        var (outcome, id) = await directory.CreatePrincipalAsync(TransportEndpoints.Actor(http), request.Login, request.DisplayName, ct);
        return Created(outcome, id);
    }

    private static async Task<IResult> UpdateUser(Guid id, UserUpdateRequest request, HttpContext http, IMailDirectory directory,
        CancellationToken ct) => request.Enabled is { } enabled
        ? Done(await directory.UpdatePrincipalAsync(TransportEndpoints.Actor(http), id, request.DisplayName, enabled, ct))
        : Failure(MailOutcome.Invalid);

    private static async Task<IResult> ListAppPasswords(Guid id, HttpContext http, IMailDirectory directory, CancellationToken ct)
    {
        var (outcome, passwords) = await directory.ListAppPasswordsAsync(TransportEndpoints.Actor(http), id, ct);
        return outcome == MailOutcome.Success ? Results.Ok(new { appPasswords = passwords }) : Failure(outcome);
    }

    private static async Task<IResult> CreateAppPassword(Guid id, AppPasswordRequest request, HttpContext http,
        IMailDirectory directory, CancellationToken ct)
    {
        if (MailScopeNames.Parse(request.Scopes) is not { } scopes) return Failure(MailOutcome.Invalid);
        var (outcome, credential, password) = await directory.CreateAppPasswordAsync(TransportEndpoints.Actor(http), id,
            request.Name, scopes, request.ExpiresInDays, ct);
        return outcome == MailOutcome.Success
            ? Results.Json(new { id = credential, password }, statusCode: StatusCodes.Status201Created) : Failure(outcome);
    }

    private static async Task<IResult> RevokeAppPassword(Guid id, HttpContext http, IMailDirectory directory, CancellationToken ct) =>
        Done(await directory.RevokeAppPasswordAsync(TransportEndpoints.Actor(http), id, ct));

    // TLS only; there is no unencrypted port to offer (009-FR-009, FR-022).
    private static IResult Connection(MailClientHosts hosts) => Results.Ok(ConnectionSettings(hosts));

    internal static object ConnectionSettings(MailClientHosts hosts) => new
    {
        imap = hosts.ImapHostName is { } imap ? new { host = imap, port = 993, security = "tls" } : null,
        submission = hosts.SubmissionHostName is { } smtp
            ? new { host = smtp, port = 465, security = "tls", startTlsPort = 587 } : null
    };

    private static async Task<IResult> ReadSettings(HttpContext http, IMailDirectory directory, CancellationToken ct)
    {
        var (outcome, settings) = await directory.ReadSettingsAsync(TransportEndpoints.Actor(http), ct);
        return outcome == MailOutcome.Success ? Results.Ok(settings) : Failure(outcome);
    }

    private static async Task<IResult> SaveSettings(MailSettingsView request, HttpContext http, IMailDirectory directory,
        CancellationToken ct) => Done(await directory.SaveSettingsAsync(TransportEndpoints.Actor(http), request, ct));

    private static object View(MailboxView x) => new
    {
        id = x.Id, kind = x.Kind == MailboxKind.User ? "user" : "shared", address = x.Address, displayName = x.DisplayName,
        ownerUserId = x.OwnerPrincipalId, enabled = x.Enabled, hold = x.Hold, usedBytes = x.UsedBytes, quotaBytes = x.QuotaBytes,
        messages = x.Messages, quotaMessages = x.QuotaMessages, retentionDays = x.RetentionDays, serviceId = x.ServiceId
    };

    internal static IResult Done(MailOutcome outcome) => outcome == MailOutcome.Success ? Results.NoContent() : Failure(outcome);

    internal static IResult Created(MailOutcome outcome, Guid id) => outcome == MailOutcome.Success
        ? Results.Json(new { id }, statusCode: StatusCodes.Status201Created) : Failure(outcome);

    internal static IResult Failure(MailOutcome outcome)
    {
        static IResult Refused(int status, string code) => AdminError.Result(status, code);
        return outcome switch
        {
            MailOutcome.Forbidden => Results.Forbid(),
            MailOutcome.NotFound => Results.NotFound(),
            MailOutcome.AddressInvalid => Refused(400, AdminError.MailAddressInvalid),
            MailOutcome.PostmasterRequired => Refused(400, AdminError.MailPostmasterRequired),
            MailOutcome.AlreadyExists => Refused(409, AdminError.AlreadyExists),
            MailOutcome.AddressReserved => Refused(409, AdminError.MailAddressReserved),
            MailOutcome.VersionConflict => Refused(409, AdminError.VersionConflict),
            MailOutcome.LimitReached => Refused(409, AdminError.LimitReached),
            MailOutcome.DomainUnavailable => Refused(409, AdminError.DomainNotVerified),
            MailOutcome.MailboxInUse => Refused(409, AdminError.MailMailboxInUse),
            MailOutcome.Held => Refused(409, AdminError.MailMailboxHeld),
            MailOutcome.MxNotReady => Refused(409, AdminError.MailMxNotReady),
            MailOutcome.UserWithoutMailbox => Refused(409, AdminError.MailUserWithoutMailbox),
            MailOutcome.NoticeUnavailable => Refused(409, AdminError.MailNoticeUnavailable),
            MailOutcome.ServiceArchived => Refused(409, AdminError.ServiceArchived),
            MailOutcome.Unavailable => Refused(503, AdminError.DnsUnavailable),
            _ => Refused(400, AdminError.InvalidRequest)
        };
    }

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public sealed record EnableRequest(Guid? PostmasterMailboxId);

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public sealed record CatchAllRequest(Guid? MailboxId);

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public sealed record MailboxRequest(Guid? DomainId, string? LocalPart, string? Kind, string? DisplayName, Guid? OwnerUserId,
        long? QuotaBytes, bool? ReuseDeletedAddress);

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public sealed record MailboxUpdateRequest(string? DisplayName, bool? Enabled, bool? Hold, long? QuotaBytes, long? QuotaMessages,
        int? RetentionDays, Guid? OwnerUserId);

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public sealed record AccessRequest(Guid? UserId, bool? Read, bool? Write, bool? SendAs);

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public sealed record AliasRequest(Guid? DomainId, string? LocalPart, Guid[]? MailboxIds, bool? ReuseDeletedAddress);

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public sealed record AliasUpdateRequest(bool? Enabled, Guid[]? MailboxIds);

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public sealed record UserRequest(string? Login, string? DisplayName);

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public sealed record UserUpdateRequest(string? DisplayName, bool? Enabled);

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public sealed record AppPasswordRequest(string? Name, string[]? Scopes, int? ExpiresInDays);
}
