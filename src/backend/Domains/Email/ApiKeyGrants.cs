namespace Rystem.CommunicationServices.Domains.Email;

/// <summary>Issuance-time shape validation; target ownership and current state require trusted persistence.</summary>
public static class ApiKeyGrants
{
    public const int Maximum = 100;

    public static bool IsValid(IReadOnlyCollection<SendGrant>? grants)
    {
        if (grants is null || grants.Count is < 1 or > Maximum) return false;
        var seen = new HashSet<(GrantTarget, Guid)>();
        foreach (var grant in grants)
        {
            if (grant is null || !string.Equals(grant.Action, "email.send", StringComparison.Ordinal) ||
                grant.Target is not (GrantTarget.Sender or GrantTarget.Group) || grant.TargetId == Guid.Empty ||
                !seen.Add((grant.Target, grant.TargetId)) || seen.Count > Maximum) return false;
        }
        return seen.Count == grants.Count;
    }
}
