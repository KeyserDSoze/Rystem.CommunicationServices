using System.Text.Json.Serialization;
using Rystem.CommunicationServices.Business.Administration;
using Rystem.CommunicationServices.Domains;
using Rystem.CommunicationServices.Domains.Email;

namespace Rystem.CommunicationServices.Business.Email;

public sealed record StoredApiKey(Guid Id, string Name, DateTimeOffset CreatedAt, DateTimeOffset ExpiresAt,
    IReadOnlyList<SendGrant> Grants, DateTimeOffset? RevokedAt = null, Guid? ReplacedBy = null, Guid ServiceId = default);

public sealed record ApiKeyIssueResult(DomainStatus Status, StoredApiKey? Key = null,
    [property: JsonIgnore] NewApiKey? Credential = null, DomainReason Reason = DomainReason.None)
{
    public override string ToString() => Status.ToString();
}

public sealed record ApiKeyListResult(DomainStatus Status, IReadOnlyList<StoredApiKey>? Keys = null);

public interface IApiKeyStore
{
    Task<ApiKeyIssueResult> IssueAsync(MembershipActor actor, string? name, int lifetimeDays,
        IReadOnlyCollection<SendGrant>? grants, CancellationToken ct);
    Task<ApiKeyIssueResult> RotateAsync(MembershipActor actor, Guid keyId, int lifetimeDays, CancellationToken ct);
    Task<DomainStatus> RevokeAsync(MembershipActor actor, Guid keyId, CancellationToken ct);
    Task<ApiKeyListResult> ListAsync(MembershipActor actor, Guid? after, int limit, CancellationToken ct,
        Guid? serviceId = null);
}
