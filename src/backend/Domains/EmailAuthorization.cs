namespace Rystem.CommunicationServices.Domains;

public enum GrantTarget { Sender = 1, Group = 2 }
public sealed record EmailDomain(Guid TenantId, Guid Id, bool Verified, bool Enabled);
public sealed record EmailSender(Guid TenantId, Guid Id, Guid DomainId, bool Enabled);
public sealed record SenderGroup(Guid TenantId, Guid Id, IReadOnlyCollection<Guid> SenderIds, bool Enabled = false);
public sealed record SendGrant(string Action, GrantTarget Target, Guid TargetId);
public sealed record ApiKeyAccess(Guid TenantId, bool Revoked, DateTimeOffset ExpiresAt, IReadOnlyCollection<SendGrant> Grants, bool TenantActive);

/// <summary>Evaluates authenticated access against trusted, current server-side domain state.</summary>
public static class EmailAuthorization
{
    public static bool CanSend(ApiKeyAccess key, EmailDomain domain, EmailSender sender,
        IReadOnlyCollection<SenderGroup> groups, DateTimeOffset now)
    {
        if (key is null || domain is null || sender is null || groups is null ||
            key.Grants is null || !key.TenantActive || key.TenantId == Guid.Empty || sender.Id == Guid.Empty ||
            domain.Id == Guid.Empty || key.Revoked || key.ExpiresAt <= now ||
            !domain.Verified || !domain.Enabled || !sender.Enabled ||
            key.TenantId != sender.TenantId || key.TenantId != domain.TenantId ||
            sender.DomainId != domain.Id)
            return false;

        foreach (var grant in key.Grants)
        {
            if (grant is null || grant.TargetId == Guid.Empty ||
                !string.Equals(grant.Action, "email.send", StringComparison.Ordinal))
                continue;
            if (grant.Target == GrantTarget.Sender && grant.TargetId == sender.Id)
                return true;
            if (grant.Target != GrantTarget.Group)
                continue;

            var matching = groups.Where(group => group is not null &&
                group.TenantId == key.TenantId && group.Id == grant.TargetId).Take(2).ToArray();
            if (matching.Length == 1 && matching[0].Enabled && matching[0].SenderIds is not null &&
                matching[0].SenderIds.Contains(sender.Id))
                return true;
        }

        return false;
    }
}
