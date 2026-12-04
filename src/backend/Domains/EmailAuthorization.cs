namespace Rystem.CommunicationServices.Domains;

public enum GrantTarget { Sender = 1, Group = 2 }
public sealed record EmailDomain(Guid TenantId, Guid Id, bool Verified, bool Enabled);
public sealed record EmailSender(Guid TenantId, Guid Id, Guid DomainId, bool Enabled);
public sealed record SenderGroup(Guid TenantId, Guid Id, IReadOnlyCollection<Guid> SenderIds);
public sealed record SendGrant(string Action, GrantTarget Target, Guid TargetId);
public sealed record ApiKeyAccess(Guid TenantId, bool Revoked, DateTimeOffset ExpiresAt, IReadOnlyCollection<SendGrant> Grants);

public static class EmailAuthorization
{
    public static bool CanSend(ApiKeyAccess key, EmailDomain domain, EmailSender sender,
        IReadOnlyCollection<SenderGroup> groups, DateTimeOffset now) => false;
}
