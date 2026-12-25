using Rystem.CommunicationServices.Business.Administration;
using Rystem.CommunicationServices.Domains.Mail;
using Rystem.CommunicationServices.Infrastructures.Mail;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Mail;

/// <summary>The administrator's read of the events of one message (003 contracts, IMailEventReader).</summary>
[Collection("DKIM signing")]
public sealed class MailEventReaderTests : PostgresHostFixture
{
    private static CancellationToken Ct => CancellationToken.None;

    [Fact]
    public async Task Only_a_current_administrator_of_the_organization_reads_the_events_of_a_message()
    {
        await using var lab = await DeliveryLab.CreateAsync(ScopedConnection, schema);
        var message = await lab.EnqueueAsync("read", "first@example.org");
        await using var peer = new FakeSmtpPeer();
        await lab.Deployment(peer).RunOnceAsync(Ct);
        var (stranger, admin) = (Guid.NewGuid(), Guid.NewGuid());
        await lab.ExecuteAsync($"""
            INSERT INTO tenants(id,name) VALUES ('{stranger}','Other');
            INSERT INTO administrators(tenant_id,id,username,password_hash,must_change_password,version)
                VALUES ('{stranger}','{admin}','other','unused',false,0);
            """);
        var reader = new PostgresMailEventReader(lab.Database);

        var events = await reader.ReadAsync(lab.Actor, message, Ct);

        Assert.Equal([MailEventType.Accepted, MailEventType.Relayed], events.Select(x => x.Type));
        Assert.Equal([1, 2], events.Select(x => x.Sequence));
        Assert.All(events, x => Assert.Equal((lab.TenantId, message), (x.TenantId, x.MessageId)));
        foreach (var actor in new[] { new MembershipActor(stranger, admin, 0), new MembershipActor(stranger, lab.AdminId, 0),
            new MembershipActor(lab.TenantId, admin, 0), new MembershipActor(lab.TenantId, lab.AdminId, 1) })
            Assert.Empty(await reader.ReadAsync(actor, message, Ct));
        Assert.Empty(await reader.ReadAsync(lab.Actor, Guid.NewGuid(), Ct));
    }
}
