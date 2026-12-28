using System.Text;
using Rystem.CommunicationServices.Domains.Mail;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Mail;

/// <summary>The event catalog and payload of specification 003 (003-FR-003, FR-004, FR-005).</summary>
public sealed class MailEventTests
{
    private static readonly Guid Id = Guid.Parse("0192f0c4-7a3e-4c1a-9b0e-5d2f4a6b8c10");
    private static readonly Guid Tenant = Guid.Parse("22222222-2222-4222-8222-222222222222");
    private static readonly Guid Message = Guid.Parse("33333333-3333-4333-8333-333333333333");
    private static readonly DateTimeOffset At = new(2026, 12, 24, 12, 0, 0, TimeSpan.Zero);

    private static MailEvent Bounce(string? reason = "mailbox_unknown", string? enhanced = "5.1.1", int? code = 550) =>
        new(Id, MailEventType.Bounced, At, Tenant, Message, 3, 0, TransportKind.Direct, 1, code, enhanced, reason);

    [Fact]
    public void The_catalog_is_exactly_the_specified_types()
    {
        Assert.Equal(["email.accepted", "email.relayed", "email.delivered", "email.deferred", "email.bounced",
            "email.failed", "email.uncertain", "email.complained"], Enum.GetValues<MailEventType>().Select(MailEventTypes.Name));
        foreach (var type in Enum.GetValues<MailEventType>())
            Assert.Equal(type, MailEventTypes.Parse(MailEventTypes.Name(type)));
        Assert.Null(MailEventTypes.Parse("email.opened"));
        Assert.Null(MailEventTypes.Parse("webhook.test"));
        Assert.Equal([MailEventType.Bounced, MailEventType.Failed, MailEventType.Complained],
            Enum.GetValues<MailEventType>().Where(MailEventTypes.IsFinal));
        Assert.Equal(["mailbox_unknown", "rejected", "domain_invalid", "null_mx", "message_too_large", "temporary",
            "throttled", "dns_unavailable", "connection_failed", "tls_policy", "expired", "authorization_denied",
            "recipient_suppressed", "transport_unavailable", "handoff_unknown", "complaint", "attachment_rejected"], MailEventTypes.Reasons);
    }

    [Fact]
    public void A_recipient_event_has_the_published_shape()
    {
        Assert.Equal("""
            {"specVersion":"1","id":"evt_0192f0c47a3e4c1a9b0e5d2f4a6b8c10","type":"email.bounced","occurredAt":"2026-12-24T12:00:00Z","tenantId":"22222222-2222-4222-8222-222222222222","data":{"messageId":"33333333-3333-4333-8333-333333333333","sequence":3,"recipientIndex":0,"transport":"direct","attempt":1,"smtpCode":550,"enhancedStatus":"5.1.1","reason":"mailbox_unknown","final":true}}
            """, Encoding.UTF8.GetString(Bounce().ToUtf8Json()));
        var empty = new MailEvent(Id, MailEventType.Relayed, At.AddMilliseconds(1.5), Tenant, Message, 2, 19,
            TransportKind.TenantRelay, null, null, null, null);
        Assert.Contains("\"occurredAt\":\"2026-12-24T12:00:00.001Z\"", Encoding.UTF8.GetString(empty.ToUtf8Json()));
        Assert.EndsWith("\"recipientIndex\":19,\"transport\":\"tenant_relay\",\"attempt\":null,\"smtpCode\":null,"
            + "\"enhancedStatus\":null,\"reason\":null,\"final\":false}}", Encoding.UTF8.GetString(empty.ToUtf8Json()));
    }

    [Fact]
    public void A_message_event_has_no_recipient_fields()
    {
        var accepted = new MailEvent(Id, MailEventType.Accepted, At, Tenant, Message, 1, null,
            TransportKind.PlatformRelay, null, null, null, null);

        Assert.EndsWith("\"data\":{\"messageId\":\"33333333-3333-4333-8333-333333333333\",\"sequence\":1,"
            + "\"transport\":\"platform_relay\",\"final\":false}}", Encoding.UTF8.GetString(accepted.ToUtf8Json()));
    }

    [Fact]
    public void An_address_is_written_only_when_given_and_only_for_a_recipient()
    {
        Assert.Contains("\"recipientIndex\":0,\"recipient\":\"anna@example.com\",\"transport\":\"direct\"",
            Encoding.UTF8.GetString(Bounce().ToUtf8Json("anna@example.com")));
        Assert.DoesNotContain("recipient\":\"", Encoding.UTF8.GetString(Bounce().ToUtf8Json()));
        var accepted = new MailEvent(Id, MailEventType.Accepted, At, Tenant, Message, 1, null,
            TransportKind.PlatformRelay, null, null, null, null);
        Assert.DoesNotContain("anna", Encoding.UTF8.GetString(accepted.ToUtf8Json("anna@example.com")));
        // The longest address an envelope takes, with characters that are escaped, still fits.
        var longest = new string('é', 64) + "@" + new string('a', 250) + ".com";
        Assert.True(Bounce().ToUtf8Json(longest).Length <= MailEvent.MaximumBytes);
    }

    [Fact]
    public void Only_values_of_the_contract_can_be_written()
    {
        // Nothing a server or a peer wrote as free text gets in (003-FR-005).
        Assert.Throws<InvalidOperationException>(() => Bounce(reason: "User unknown").ToUtf8Json());
        Assert.Throws<InvalidOperationException>(() => Bounce(enhanced: "5.1.1 No such user").ToUtf8Json());
        Assert.Throws<InvalidOperationException>(() => Bounce(code: 99).ToUtf8Json());
        Assert.Equal("MailEvent [redacted]", Bounce().ToString());
        Assert.True(Bounce().ToUtf8Json().Length <= MailEvent.MaximumBytes);
    }
}
