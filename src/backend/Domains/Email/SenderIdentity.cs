namespace Rystem.CommunicationServices.Domains.Email;

/// <summary>Conservative SMTP mailbox subset for managed sender identities, not a general MIME parser.</summary>
public static class SenderAddress
{
    private const string AtomSpecials = "!#$%&'*+-/=?^_`{|}~";

    public static string? Normalize(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > 1024 ||
            value.Any(c => char.IsWhiteSpace(c) || char.IsControl(c))) return null;
        var at = value.IndexOf('@');
        if (at is < 1 or > 64 || at != value.LastIndexOf('@') || at == value.Length - 1) return null;
        var local = value[..at];
        if (local.Split('.').Any(atom => atom.Length == 0 ||
            atom.Any(c => !char.IsAsciiLetterOrDigit(c) && !AtomSpecials.Contains(c)))) return null;
        var rawDomain = value[(at + 1)..];
        if (rawDomain.EndsWith('.')) return null;
        var domain = DomainName.Normalize(rawDomain);
        if (domain is null || local.Length + 1 + domain.Length > 254) return null;
        return local + "@" + domain;
    }
}

/// <summary>Immutable identity binding; eligibility must be evaluated using trusted current state.</summary>
public sealed record SenderIdentity(Guid TenantId, Guid Id, Guid DomainId, string Address, bool Enabled)
{
    public static SenderIdentity? TryCreate(Guid tenantId, Guid id, string? address,
        DomainRegistration domain, bool tenantActive, DateTimeOffset now, DomainAdmissionPolicy policy)
    {
        var normalized = SenderAddress.Normalize(address);
        if (normalized is null || domain is null) return null;
        var sender = new SenderIdentity(tenantId, id, domain.Id, normalized, true);
        return sender.IsEligible(domain, tenantActive, now, policy) ? sender : null;
    }

    public bool IsEligible(DomainRegistration domain, bool tenantActive, DateTimeOffset now,
        DomainAdmissionPolicy policy)
    {
        if (!tenantActive || !Enabled || TenantId == Guid.Empty || Id == Guid.Empty ||
            DomainId == Guid.Empty || domain is null || policy is null ||
            domain.TenantId != TenantId || domain.Id != DomainId ||
            !domain.Enabled || !domain.Claimed || !domain.Verified || !domain.PolicyAllowed ||
            domain.VerifiedUntil is not { } until || until <= now ||
            !string.Equals(DomainName.Normalize(domain.Name), domain.Name, StringComparison.Ordinal) ||
            !policy.IsAllowed(domain.Name)) return false;

        var normalized = SenderAddress.Normalize(Address);
        return normalized is not null && string.Equals(normalized, Address, StringComparison.Ordinal) &&
            string.Equals(normalized[(normalized.LastIndexOf('@') + 1)..], domain.Name, StringComparison.Ordinal);
    }
}
