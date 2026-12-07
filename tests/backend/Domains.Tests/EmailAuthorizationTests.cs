using Rystem.CommunicationServices.Domains;
using Xunit;

namespace Rystem.CommunicationServices.Tests;

public sealed class EmailAuthorizationTests
{
    private static readonly Guid Tenant = Guid.NewGuid(), OtherTenant = Guid.NewGuid();
    private static readonly Guid DomainId = Guid.NewGuid(), SenderId = Guid.NewGuid(), GroupId = Guid.NewGuid();
    private static readonly DateTimeOffset Now = new(2026, 12, 4, 12, 0, 0, TimeSpan.Zero);
    private static readonly EmailDomain Domain = new(Tenant, DomainId, true, true);
    private static readonly EmailSender Sender = new(Tenant, SenderId, DomainId, true);
    private static readonly SenderGroup Group = new(Tenant, GroupId, new[] { SenderId }, true);
    private static ApiKeyAccess Key(params SendGrant[] grants) => new(Tenant, false, Now.AddHours(1), grants, true);
    private static SendGrant Direct => new("email.send", GrantTarget.Sender, SenderId);
    private static SendGrant ByGroup => new("email.send", GrantTarget.Group, GroupId);

    [Fact] public void Explicit_sender_grant_allows_send() =>
        Assert.True(EmailAuthorization.CanSend(Key(Direct), Domain, Sender, [], Now));

    [Fact] public void Group_grant_allows_member() =>
        Assert.True(EmailAuthorization.CanSend(Key(ByGroup), Domain, Sender, [Group], Now));

    [Fact]
    public void Group_can_span_verified_domains_in_same_tenant()
    {
        var secondDomain = new EmailDomain(Tenant, Guid.NewGuid(), true, true);
        var secondSender = new EmailSender(Tenant, Guid.NewGuid(), secondDomain.Id, true);
        var group = Group with { SenderIds = [SenderId, secondSender.Id] };
        Assert.True(EmailAuthorization.CanSend(Key(ByGroup), Domain, Sender, [group], Now));
        Assert.True(EmailAuthorization.CanSend(Key(ByGroup), secondDomain, secondSender, [group], Now));
        Assert.False(EmailAuthorization.CanSend(Key(ByGroup), secondDomain with { Verified = false }, secondSender, [group], Now));
    }

    [Fact] public void Disabled_group_denies_even_when_membership_matches() =>
        Assert.False(EmailAuthorization.CanSend(Key(ByGroup), Domain, Sender, [Group with { Enabled = false }], Now));

    [Fact] public void Missing_group_enabled_state_defaults_to_denial() =>
        Assert.False(EmailAuthorization.CanSend(Key(ByGroup), Domain, Sender, [new(Tenant,GroupId,[SenderId])], Now));

    [Fact] public void Direct_grant_is_independent_of_disabled_group() =>
        Assert.True(EmailAuthorization.CanSend(Key(ByGroup,Direct), Domain, Sender, [Group with { Enabled = false }], Now));

    [Fact] public void No_grants_deny() =>
        Assert.False(EmailAuthorization.CanSend(Key(), Domain, Sender, [], Now));

    [Fact] public void Different_action_denies() =>
        Assert.False(EmailAuthorization.CanSend(Key(Direct with { Action = "email.read" }), Domain, Sender, [], Now));

    [Fact] public void Unknown_sender_denies() =>
        Assert.False(EmailAuthorization.CanSend(Key(Direct with { TargetId = Guid.NewGuid() }), Domain, Sender, [], Now));

    [Fact] public void Unknown_group_denies() =>
        Assert.False(EmailAuthorization.CanSend(Key(ByGroup), Domain, Sender, [], Now));

    [Fact] public void Nonmember_denies() =>
        Assert.False(EmailAuthorization.CanSend(Key(ByGroup), Domain, Sender, [Group with { SenderIds = [] }], Now));

    [Fact] public void Foreign_group_denies() =>
        Assert.False(EmailAuthorization.CanSend(Key(ByGroup), Domain, Sender, [Group with { TenantId = OtherTenant }], Now));

    [Fact] public void Foreign_key_denies() =>
        Assert.False(EmailAuthorization.CanSend(Key(Direct) with { TenantId = OtherTenant }, Domain, Sender, [], Now));

    [Fact] public void Foreign_sender_denies() =>
        Assert.False(EmailAuthorization.CanSend(Key(Direct), Domain, Sender with { TenantId = OtherTenant }, [], Now));

    [Fact] public void Foreign_domain_denies() =>
        Assert.False(EmailAuthorization.CanSend(Key(Direct), Domain with { TenantId = OtherTenant }, Sender, [], Now));

    [Fact] public void Wrong_domain_denies() =>
        Assert.False(EmailAuthorization.CanSend(Key(Direct), Domain with { Id = Guid.NewGuid() }, Sender, [], Now));

    [Fact] public void Unverified_domain_denies() =>
        Assert.False(EmailAuthorization.CanSend(Key(Direct), Domain with { Verified = false }, Sender, [], Now));

    [Fact] public void Disabled_domain_denies() =>
        Assert.False(EmailAuthorization.CanSend(Key(Direct), Domain with { Enabled = false }, Sender, [], Now));

    [Fact] public void Disabled_sender_denies() =>
        Assert.False(EmailAuthorization.CanSend(Key(Direct), Domain, Sender with { Enabled = false }, [], Now));

    [Fact] public void Revoked_key_denies() =>
        Assert.False(EmailAuthorization.CanSend(Key(Direct) with { Revoked = true }, Domain, Sender, [], Now));

    [Fact] public void Expired_key_denies_at_boundary() =>
        Assert.False(EmailAuthorization.CanSend(Key(Direct) with { ExpiresAt = Now }, Domain, Sender, [], Now));

    [Fact] public void Empty_tenant_denies_even_if_all_match() =>
        Assert.False(EmailAuthorization.CanSend(Key(Direct) with { TenantId = Guid.Empty }, Domain with { TenantId = Guid.Empty }, Sender with { TenantId = Guid.Empty }, [], Now));

    [Fact] public void Unknown_target_kind_denies() =>
        Assert.False(EmailAuthorization.CanSend(Key(Direct with { Target = (GrantTarget)99 }), Domain, Sender, [], Now));

    [Fact] public void Duplicate_group_identity_denies() =>
        Assert.False(EmailAuthorization.CanSend(Key(ByGroup), Domain, Sender, [Group, Group with { SenderIds = [] }], Now));

    [Fact] public void Suspended_tenant_denies_even_valid_key() =>
        Assert.False(EmailAuthorization.CanSend(Key(Direct) with { TenantActive = false }, Domain, Sender, [], Now));
}
