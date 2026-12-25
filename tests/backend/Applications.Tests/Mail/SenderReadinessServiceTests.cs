using Rystem.CommunicationServices.Business.Mail;
using Rystem.CommunicationServices.Business.Mail.Dns;
using Rystem.CommunicationServices.Domains.Mail.Dns;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Mail;

/// <summary>What direct delivery requires in the sender domain, as the trusted resolver answers it (002-FR-041).</summary>
public sealed class SenderReadinessServiceTests
{
    private static readonly DirectDns Platform = new("mx.platform.test", "spf.platform.test", "bounce");
    private static CancellationToken Ct => CancellationToken.None;

    private static Resolver Published() => new()
    {
        [("bounce.mail.test", DnsRecordType.Mx)] = [new("mx.platform.test", 300, 10)],
        [("bounce.mail.test", DnsRecordType.Txt)] = [new("v=spf1 include:spf.platform.test -all", 300)],
        [("_dmarc.mail.test", DnsRecordType.Txt)] = [new("v=DMARC1; p=none", 300)]
    };

    private sealed class Resolver : Dictionary<(string, DnsRecordType), DnsAnswer[]>, IDnsLookup
    {
        public bool Down { get; set; }
        public bool Authenticated { get; set; }

        public Task<DnsLookupResult> LookupAsync(string name, DnsRecordType type, CancellationToken ct) => Task.FromResult(
            Down ? new DnsLookupResult(DnsLookupStatus.Unavailable, [], name, false)
            : TryGetValue((name, type), out var answers)
                ? new(DnsLookupStatus.Ok, answers, name, Authenticated)
                : new(DnsLookupStatus.NxDomain, [], name, Authenticated));
    }

    private static Task<IReadOnlyList<string>> CheckAsync(Resolver resolver, DirectDns? platform = null,
        bool authenticated = false) =>
        new SenderReadinessService(resolver, authenticated).CheckAsync("mail.test", platform ?? Platform, Ct);

    [Fact]
    public async Task A_domain_with_every_record_is_ready() => Assert.Empty(await CheckAsync(Published()));

    [Fact]
    public async Task Each_record_that_is_missing_or_wrong_is_named()
    {
        var resolver = Published();
        resolver[("bounce.mail.test", DnsRecordType.Mx)] = [new("mx.elsewhere.test", 300, 10)];
        Assert.Equal(["return_mx"], await CheckAsync(resolver));
        resolver[("bounce.mail.test", DnsRecordType.Txt)] = [new("v=spf1 include:spf.elsewhere.test -all", 300)];
        resolver.Remove(("_dmarc.mail.test", DnsRecordType.Txt));
        Assert.Equal(["return_mx", "spf", "dmarc"], await CheckAsync(resolver));
    }

    [Fact]
    public async Task A_resolver_that_cannot_answer_never_makes_a_domain_ready()
    {
        var resolver = Published();
        resolver.Down = true;
        Assert.Equal(["return_mx", "spf", "dmarc"], await CheckAsync(resolver));
    }

    [Fact]
    public async Task Where_validated_answers_are_required_others_do_not_count()
    {
        var resolver = Published();
        Assert.Equal(3, (await CheckAsync(resolver, authenticated: true)).Count);
        resolver.Authenticated = true;
        Assert.Empty(await CheckAsync(resolver, authenticated: true));
    }

    [Fact]
    public async Task Without_the_platform_values_nothing_can_be_right() => Assert.Equal(["return_mx", "spf"],
        await CheckAsync(Published(), new(null, null, "bounce")));

    [Fact]
    public async Task The_worker_checks_a_claimed_domain_and_saves_what_is_missing()
    {
        var resolver = Published();
        resolver.Remove(("_dmarc.mail.test", DnsRecordType.Txt));
        var store = new Leases(new ReadinessLease(Guid.NewGuid(), Guid.NewGuid(), "mail.test", Guid.NewGuid(), Platform));
        var service = new ReadinessRefreshService(store, new SenderReadinessService(resolver));

        Assert.True(await service.RunOnceAsync(Ct));
        Assert.Equal(["dmarc"], store.Saved);
        Assert.False(await service.RunOnceAsync(Ct));
    }

    private sealed class Leases(ReadinessLease? next) : IReadinessRefreshStore
    {
        public IReadOnlyList<string>? Saved { get; private set; }

        public Task<ReadinessLease?> ClaimReadinessAsync(CancellationToken ct)
        {
            var lease = next;
            next = null;
            return Task.FromResult(lease);
        }

        public Task<bool> CompleteReadinessAsync(ReadinessLease lease, IReadOnlyList<string> missing, CancellationToken ct)
        {
            Saved = missing;
            return Task.FromResult(true);
        }
    }
}
