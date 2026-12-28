using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Time.Testing;
using Rystem.CommunicationServices.Domains.Mail;
using Xunit;

namespace Rystem.CommunicationServices.Client.Tests;

/// <summary>Webhook verification against the published format of specification 003 (010-US-04).</summary>
public sealed class WebhookTests
{
    private const string SecretA = "whsec_AAECAwQFBgcICQoLDA0ODxAREhMUFRYXGBkaGxwdHh8=";
    private const string SecretB = "whsec_ICEiIyQlJicoKSorLC0uLzAxMjM0NTY3ODk6Ozw9Pj8=";
    private const string Id = "evt_0192f0c47a3e4c1a9b0e5d2f4a6b8c10";
    private const long Sent = 1798113600;
    private const string SignatureA = "v1,xIFw1pZoMA7Dt+TURk2V064AIa0BS15kTwmjHzHBFM8=";
    private const string SignatureB = "v1,rvNap0amUtosRufGpLcCS38KdlhnAZNzGuCFfnIieQM=";
    private const string Body =
        """{"specVersion":"1","id":"evt_0192f0c47a3e4c1a9b0e5d2f4a6b8c10","type":"webhook.test","occurredAt":"2026-12-24T12:00:00Z","tenantId":"22222222-2222-4222-8222-222222222222","data":{}}""";

    private static RystemWebhookVerifier Verifier(string[]? secrets = null, long now = Sent, TimeSpan? tolerance = null) =>
        new(secrets ?? [SecretA], tolerance, new FakeTimeProvider(DateTimeOffset.FromUnixTimeSeconds(now)));

    private static Func<string, IEnumerable<string?>> Headers(string? id = Id, string? timestamp = "1798113600",
        string? signature = SignatureA, string? repeated = null)
    {
        var values = new Dictionary<string, string?>
        {
            ["webhook-id"] = id, ["webhook-timestamp"] = timestamp, ["webhook-signature"] = signature
        };
        return name => values[name] is { } value ? name == repeated ? [value, value] : [value] : [];
    }

    private static byte[] Bytes(string text) => Encoding.UTF8.GetBytes(text);

    private static string Sign(string secret, string id, long timestamp, byte[] body)
    {
        byte[] content = [.. Encoding.ASCII.GetBytes($"{id}.{timestamp}."), .. body];
        return "v1," + Convert.ToBase64String(HMACSHA256.HashData(Convert.FromBase64String(secret[6..]), content));
    }

    private static void Refused(RystemWebhookVerifier verifier, Func<string, IEnumerable<string?>> headers, byte[] body)
    {
        Assert.False(verifier.TryVerify(headers, body, out var none));
        Assert.Null(none);
        var error = Assert.Throws<RystemWebhookVerificationException>(() => verifier.Verify(headers, body));
        // One text for every reason: nothing says which part matched, and nothing of the request is repeated.
        Assert.Equal(new RystemWebhookVerificationException().Message, error.Message);
        Assert.Null(error.InnerException);
    }

    /// <summary>A request signed as the server signs it, refused only for what its content says.</summary>
    private static void RefusedThoughSigned(string body, string id = Id) =>
        Refused(Verifier(), Headers(id: id, signature: Sign(SecretA, id, Sent, Bytes(body))), Bytes(body));

    [Theory]
    [InlineData(SecretA, SignatureA)]
    [InlineData(SecretB, SignatureB)]
    [InlineData(SecretA, SignatureB + " " + SignatureA)]
    [InlineData(SecretB, SignatureB + " " + SignatureA)]
    [InlineData(SecretA, "v2,anything " + SignatureA)]
    public void The_published_vector_verifies(string secret, string signature)
    {
        var verified = Verifier([secret]).Verify(Headers(signature: signature), Bytes(Body));
        Assert.Equal((Id, EmailEventType.WebhookTest, "webhook.test", "1"),
            (verified.Id, verified.Type, verified.RawType, verified.SpecVersion));
        Assert.Equal(new DateTimeOffset(2026, 12, 24, 12, 0, 0, TimeSpan.Zero), verified.OccurredAt);
        Assert.Equal(Guid.Parse("22222222-2222-4222-8222-222222222222"), verified.TenantId);
        Assert.Null(verified.MessageId);
    }

    [Fact]
    public void Either_secret_of_a_rotation_verifies()
    {
        var verifier = Verifier([SecretB, SecretA]);
        Assert.Equal(Id, verifier.Verify(Headers(signature: SignatureA), Bytes(Body)).Id);
        Assert.Equal(Id, verifier.Verify(Headers(signature: SignatureB), Bytes(Body)).Id);
    }

    [Fact]
    public void Anything_tampered_with_is_refused()
    {
        var verifier = Verifier();
        var body = Bytes(Body);
        Refused(Verifier([SecretB]), Headers(), body);
        Refused(verifier, Headers(), Bytes(Body.Replace("webhook.test", "email.bounced", StringComparison.Ordinal)));
        Refused(verifier, Headers(), Bytes(Body + " "));
        Refused(verifier, Headers(), [0xEF, 0xBB, 0xBF, .. body]);
        Refused(verifier, Headers(id: Id[..^1] + "1"), body);
        Refused(verifier, Headers(timestamp: "1798113601"), body);
        Refused(verifier, Headers(timestamp: "01798113600"), body);
        Refused(verifier, Headers(signature: SignatureA.Replace("xIF", "xIG", StringComparison.Ordinal)), body);
        Refused(verifier, Headers(signature: SignatureA[3..]), body);
        Refused(verifier, Headers(signature: "v2," + SignatureA[3..]), body);
        Refused(verifier, Headers(signature: SignatureB), body);
        Refused(verifier, Headers(signature: SignatureA + ",x"), body);
    }

    [Theory]
    [InlineData("webhook-id")]
    [InlineData("webhook-timestamp")]
    [InlineData("webhook-signature")]
    public void A_missing_empty_or_repeated_header_is_refused(string header)
    {
        Func<string, IEnumerable<string?>> With(string?[] values) =>
            name => name == header ? values : Headers()(name);
        var valid = Headers()(header).Single();
        Refused(Verifier(), With([]), Bytes(Body));
        Refused(Verifier(), With([""]), Bytes(Body));
        Refused(Verifier(), With([null]), Bytes(Body));
        Refused(Verifier(), Headers(repeated: header), Bytes(Body));
        Refused(Verifier(), With([valid, "other"]), Bytes(Body));
    }

    [Theory]
    [InlineData(" 1798113600")]
    [InlineData("+1798113600")]
    [InlineData("-1")]
    [InlineData("1798113600.0")]
    [InlineData("9999999999999999999999")]
    public void A_timestamp_that_is_not_whole_seconds_is_refused(string timestamp) =>
        Refused(Verifier(), Headers(timestamp: timestamp), Bytes(Body));

    [Theory]
    [InlineData(300, true)]
    [InlineData(-300, true)]
    [InlineData(301, false)]
    [InlineData(-301, false)]
    public void A_request_further_than_five_minutes_from_the_clock_is_refused(int skew, bool accepted)
    {
        Assert.Equal(accepted, Verifier(now: Sent + skew).TryVerify(Headers(), Bytes(Body), out _));
        Assert.True(Verifier(now: Sent + skew, tolerance: TimeSpan.FromMinutes(10)).TryVerify(Headers(), Bytes(Body), out _));
    }

    [Fact]
    public void A_signed_body_must_still_be_the_event_of_its_headers()
    {
        RefusedThoughSigned(Body, id: "evt_another");
        RefusedThoughSigned(Body.Replace("\"specVersion\":\"1\"", "\"specVersion\":\"2\"", StringComparison.Ordinal));
        RefusedThoughSigned(Body.Replace("\"specVersion\":\"1\",", "", StringComparison.Ordinal));
        RefusedThoughSigned(Body.Replace("\"data\":{}", "\"data\":[]", StringComparison.Ordinal));
        RefusedThoughSigned("not json");
        RefusedThoughSigned("[]");
        RefusedThoughSigned("null");
        RefusedThoughSigned(Body[..^1] + ",\"padding\":\"" + new string('x', 64 * 1024) + "\"}");
    }

    [Fact]
    public void An_unknown_type_and_unknown_members_are_accepted()
    {
        var body = Bytes(Body.Replace("webhook.test", "mailbox.received", StringComparison.Ordinal)
            .Replace("\"data\":{}", "\"data\":{\"later\":{\"a\":[1]}},\"new\":true", StringComparison.Ordinal));
        var verified = Verifier().Verify(Headers(signature: Sign(SecretA, Id, Sent, body)), body);
        Assert.Equal((EmailEventType.Unknown, "mailbox.received"), (verified.Type, verified.RawType));
    }

    [Fact]
    public void What_the_server_signs_and_writes_verifies_and_is_typed()
    {
        var tenant = Guid.NewGuid();
        var message = Guid.NewGuid();
        var at = new DateTimeOffset(2026, 12, 24, 12, 0, 0, 123, TimeSpan.Zero);
        var keys = new[] { WebhookSignature.ParseSecret(SecretB)!, WebhookSignature.ParseSecret(SecretA)! };
        EmailEvent Deliver(Guid id, byte[] body)
        {
            var identifier = MailEvent.Identifier(id);
            var signature = WebhookSignature.Header(keys, identifier, Sent, body);
            return Verifier().Verify(Headers(identifier, Sent.ToString(CultureInfo.InvariantCulture), signature), body);
        }

        var eventId = Guid.NewGuid();
        var bounced = Deliver(eventId, new MailEvent(eventId, MailEventType.Bounced, at, tenant, message, 3, 1,
            TransportKind.Direct, 2, 550, "5.1.1", "mailbox_unknown").ToUtf8Json("gone@example.org"));
        Assert.Equal((EmailEventType.Bounced, tenant, (Guid?)message, (int?)3, (int?)1, "gone@example.org"),
            (bounced.Type, bounced.TenantId, bounced.MessageId, bounced.Sequence, bounced.RecipientIndex, bounced.Recipient));
        Assert.Equal(((DeliveryTransport?)DeliveryTransport.Direct, (int?)2, (int?)550, "5.1.1",
                (DeliveryReason?)DeliveryReason.MailboxUnknown, (bool?)true),
            (bounced.Transport, bounced.Attempt, bounced.SmtpCode, bounced.EnhancedStatus, bounced.Reason, bounced.IsFinal));
        Assert.Equal(at, bounced.OccurredAt);

        var types = Enum.GetValues<MailEventType>().Select(type =>
        {
            var id = Guid.NewGuid();
            return Deliver(id, new MailEvent(id, type, at, tenant, message, 1, null, null, null, null, null, null).ToUtf8Json()).Type;
        }).ToArray();
        Assert.DoesNotContain(EmailEventType.Unknown, types);
        Assert.Equal(types.Length, types.Distinct().Count());

        var test = Guid.NewGuid();
        Assert.Equal(EmailEventType.WebhookTest, Deliver(test, WebhookTestPayload.ToUtf8Json(test, at, tenant)).Type);
    }

    [Theory]
    [InlineData("")]
    [InlineData("AAECAwQFBgcICQoLDA0ODxAREhMUFRYXGBkaGxwdHh8=")]
    [InlineData("whsec_")]
    [InlineData("whsec_AAECAwQF")]
    [InlineData("whsec_not base64 at all, with thirty-two bytes")]
    public void A_secret_that_is_not_one_of_the_service_is_refused_without_being_repeated(string secret)
    {
        var error = Assert.Throws<ArgumentException>(() => new RystemWebhookVerifier([SecretA, secret]));
        if (secret.Length > 6) Assert.DoesNotContain(secret, error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void A_verifier_needs_a_secret_and_a_positive_tolerance()
    {
        Assert.Throws<ArgumentException>(() => new RystemWebhookVerifier([]));
        Assert.Throws<ArgumentOutOfRangeException>(() => new RystemWebhookVerifier([SecretA], TimeSpan.Zero));
        Assert.DoesNotContain("whsec_", new RystemWebhookVerifier([SecretA]).ToString()!, StringComparison.Ordinal);
    }
}
