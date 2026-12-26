using Rystem.CommunicationServices.Business.Administration;
using Rystem.CommunicationServices.Business.Mail.Mailboxes;
using Rystem.CommunicationServices.Domains.Mail.Authentication;

namespace Rystem.CommunicationServices.Business.Mail.Users;

public sealed record IdentityProviderView(Guid Id, IdentityProviderSettings Settings);

public sealed record IdentityLinkView(Guid Id, Guid ProviderId, string ProviderName, string Subject, string CreatedBy,
    DateTimeOffset CreatedAt, DateTimeOffset? LastUsedAt);

/// <summary>How an organization's mail users may prove who they are besides app passwords: identity providers, the
/// identities linked to users, and one-time codes for the settings page. A change that gives access to a mailbox is
/// told to its user in their Inbox, or not made (OQ-031).</summary>
public interface IMailIdentityDirectory
{
    Task<(MailOutcome Outcome, IReadOnlyList<IdentityProviderView> Providers)> ListProvidersAsync(MembershipActor actor, CancellationToken ct);
    Task<(MailOutcome Outcome, Guid Id)> CreateProviderAsync(MembershipActor actor, IdentityProviderSettings? settings, CancellationToken ct);
    Task<MailOutcome> UpdateProviderAsync(MembershipActor actor, Guid id, IdentityProviderSettings? settings, CancellationToken ct);
    Task<MailOutcome> DeleteProviderAsync(MembershipActor actor, Guid id, CancellationToken ct);
    Task<(MailOutcome Outcome, string? Code, DateTimeOffset Expires)> CreateInvitationAsync(MembershipActor actor, Guid principalId,
        CancellationToken ct);
    Task<(MailOutcome Outcome, IReadOnlyList<IdentityLinkView> Links)> ListLinksAsync(MembershipActor actor, Guid principalId,
        CancellationToken ct);
    Task<(MailOutcome Outcome, Guid Id)> LinkAsync(MembershipActor actor, Guid principalId, Guid providerId, string? subject,
        CancellationToken ct);
    Task<MailOutcome> UnlinkAsync(MembershipActor actor, Guid linkId, CancellationToken ct);
}
