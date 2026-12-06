using Rystem.CommunicationServices.Domains.Email;
using Xunit;

namespace Rystem.CommunicationServices.Tests;

public sealed class SenderIdentityTests
{
    private static readonly Guid Tenant = Guid.NewGuid(), DomainId = Guid.NewGuid(), SenderId = Guid.NewGuid();
    private static readonly DateTimeOffset Now = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);
    private static readonly DomainAdmissionPolicy Policy = new(allowTestDomains: true);
    private static readonly DomainRegistration Domain = new(Tenant, DomainId, "mail.test", "unused",
        true, Now.AddHours(1), true, true);

    [Theory]
    [InlineData("Sales+EU@MAIL.TEST", "Sales+EU@mail.test")]
    [InlineData("a.b_c-1@bücher.test", "a.b_c-1@xn--bcher-kva.test")]
    [InlineData("o'neil@mail.test", "o'neil@mail.test")]
    public void Normalizes_only_the_domain(string input, string expected) =>
        Assert.Equal(expected, SenderAddress.Normalize(input));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" Sales@mail.test")]
    [InlineData("Sales@mail.test ")]
    [InlineData("Name <sales@mail.test>")]
    [InlineData("a@mail.test,b@mail.test")]
    [InlineData("a(comment)@mail.test")]
    [InlineData("\"a b\"@mail.test")]
    [InlineData("a..b@mail.test")]
    [InlineData(".a@mail.test")]
    [InlineData("a.@mail.test")]
    [InlineData("à@mail.test")]
    [InlineData("a@localhost")]
    [InlineData("a@127.0.0.1")]
    [InlineData("a@mail.test.")]
    [InlineData("a@b@mail.test")]
    [InlineData("a@ mail.test")]
    [InlineData("a@mail.test\r\nBcc:x@mail.test")]
    public void Rejects_ambiguous_or_unsupported_mailboxes(string? value) =>
        Assert.Null(SenderAddress.Normalize(value));

    [Fact]
    public void Enforces_octet_limits_on_ascii_wire_address()
    {
        Assert.NotNull(SenderAddress.Normalize(new string('a', 64) + "@mail.test"));
        Assert.Null(SenderAddress.Normalize(new string('a', 65) + "@mail.test"));
        var domain = string.Join(".", new string('b', 63), new string('c', 63), new string('d', 59), "test");
        Assert.Equal(254, SenderAddress.Normalize(new string('a', 61) + "@" + domain)!.Length);
        Assert.Null(SenderAddress.Normalize(new string('a', 62) + "@" + domain));
    }

    [Fact]
    public void Creates_identity_for_exact_current_domain()
    {
        var sender = Assert.IsType<SenderIdentity>(Create("Sales@MAIL.TEST"));
        Assert.Equal("Sales@mail.test", sender.Address);
        Assert.Equal(Tenant, sender.TenantId);
        Assert.Equal(DomainId, sender.DomainId);
        Assert.Equal(SenderId, sender.Id);
        Assert.True(sender.Enabled);
        Assert.True(sender.IsEligible(Domain, true, Now, Policy));
        Assert.Null(Create("Sales@child.mail.test"));
        Assert.Null(Create("Sales@other.test"));
    }

    [Fact]
    public void Rejects_invalid_creation_and_stale_or_ineligible_current_state()
    {
        var sender = Assert.IsType<SenderIdentity>(Create("a@mail.test"));
        foreach (var invalid in new[] {
            Domain with { TenantId = Guid.NewGuid() },
            Domain with { Name = "other.test" }, Domain with { Name = "MAIL.TEST" },
            Domain with { Enabled = false }, Domain with { Claimed = false },
            Domain with { Verified = false }, Domain with { PolicyAllowed = false },
            Domain with { VerifiedUntil = null }, Domain with { VerifiedUntil = Now },
            Domain with { VerifiedUntil = Now.AddTicks(-1) }
        })
        {
            Assert.False(sender.IsEligible(invalid, true, Now, Policy));
            Assert.Null(SenderIdentity.TryCreate(Tenant, SenderId, "a@mail.test", invalid, true, Now, Policy));
        }
        Assert.False(sender.IsEligible(Domain with { Id = Guid.NewGuid() }, true, Now, Policy));
        Assert.False(sender.IsEligible(Domain, false, Now, Policy));
        Assert.False((sender with { Enabled = false }).IsEligible(Domain, true, Now, Policy));
        Assert.False((sender with { Address = "a@MAIL.TEST" }).IsEligible(Domain, true, Now, Policy));
        Assert.False(sender.IsEligible(Domain, true, Now, new DomainAdmissionPolicy()));
        Assert.Null(SenderIdentity.TryCreate(Tenant, Guid.Empty, "a@mail.test", Domain, true, Now, Policy));
        Assert.Null(SenderIdentity.TryCreate(Tenant, SenderId, "a@mail.test", Domain, false, Now, Policy));
    }

    private static SenderIdentity? Create(string address) =>
        SenderIdentity.TryCreate(Tenant, SenderId, address, Domain, true, Now, Policy);
}
