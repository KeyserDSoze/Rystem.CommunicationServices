using System.Text;
using Rystem.CommunicationServices.Domains.Mail;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Mail;

/// <summary>The webhook request format of specification 003 (003-FR-009, FR-010, FR-011).</summary>
public sealed class WebhookSignatureTests
{
    private const string Id = "evt_0192f0c47a3e4c1a9b0e5d2f4a6b8c10";
    private const long Timestamp = 1798113600;
    private const string Body = """{"specVersion":"1","id":"evt_0192f0c47a3e4c1a9b0e5d2f4a6b8c10","type":"webhook.test","occurredAt":"2026-12-24T12:00:00Z","tenantId":"22222222-2222-4222-8222-222222222222","data":{}}""";
    private const string SecretA = "whsec_AAECAwQFBgcICQoLDA0ODxAREhMUFRYXGBkaGxwdHh8=";
    private const string SecretB = "whsec_ICEiIyQlJicoKSorLC0uLzAxMjM0NTY3ODk6Ozw9Pj8=";
    private const string SignatureA = "v1,xIFw1pZoMA7Dt+TURk2V064AIa0BS15kTwmjHzHBFM8=";
    private const string SignatureB = "v1,rvNap0amUtosRufGpLcCS38KdlhnAZNzGuCFfnIieQM=";
    private static readonly byte[] KeyA = Enumerable.Range(0, 32).Select(x => (byte)x).ToArray();
    private static readonly byte[] KeyB = Enumerable.Range(32, 32).Select(x => (byte)x).ToArray();
    private static readonly byte[] Bytes = Encoding.UTF8.GetBytes(Body);
    private static readonly DateTimeOffset Sent = DateTimeOffset.FromUnixTimeSeconds(Timestamp);

    [Fact]
    public void The_published_test_vector_is_what_the_server_signs()
    {
        Assert.Equal(SecretA, WebhookSignature.SecretText(KeyA));
        Assert.Equal(SecretB, WebhookSignature.SecretText(KeyB));
        Assert.Equal(KeyA, WebhookSignature.ParseSecret(SecretA));
        Assert.Equal(SignatureA, WebhookSignature.Sign(KeyA, Id, Timestamp, Bytes));
        Assert.Equal(SignatureB, WebhookSignature.Sign(KeyB, Id, Timestamp, Bytes));
        var test = WebhookTestPayload.ToUtf8Json(Guid.Parse("0192f0c4-7a3e-4c1a-9b0e-5d2f4a6b8c10"),
            new DateTimeOffset(2026, 12, 24, 12, 0, 0, TimeSpan.Zero), Guid.Parse("22222222-2222-4222-8222-222222222222"));
        Assert.Equal(Body, Encoding.UTF8.GetString(test));
    }

    [Fact]
    public void A_rotation_overlap_sends_one_signature_for_each_secret_newest_first()
    {
        Assert.Equal(SignatureB + " " + SignatureA, WebhookSignature.Header([KeyB, KeyA], Id, Timestamp, Bytes));
        Assert.Equal(SignatureA, WebhookSignature.Header([KeyA], Id, Timestamp, Bytes));
        var both = WebhookSignature.Header([KeyB, KeyA], Id, Timestamp, Bytes);
        Assert.True(Verify(KeyA, both));
        Assert.True(Verify(KeyB, both));
        Assert.Throws<ArgumentException>(() => WebhookSignature.Header([], Id, Timestamp, Bytes));
        Assert.Throws<ArgumentException>(() => WebhookSignature.Header([KeyA, KeyB, KeyA], Id, Timestamp, Bytes));
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(300, true)]
    [InlineData(-300, true)]
    [InlineData(301, false)]
    [InlineData(-301, false)]
    public void A_receiver_accepts_five_minutes_of_clock_difference(int seconds, bool accepted) =>
        Assert.Equal(accepted, WebhookSignature.Verify(KeyA, Id, "1798113600", SignatureA, Bytes, Sent.AddSeconds(seconds)));

    [Fact]
    public void A_receiver_refuses_what_was_not_signed()
    {
        Assert.True(Verify(KeyA, SignatureA));
        Assert.True(Verify(KeyA, "v2,anything " + SignatureB + " " + SignatureA));
        Assert.False(Verify(KeyB, SignatureA));
        Assert.False(Verify(KeyA, "v2," + SignatureA[3..]));
        Assert.False(Verify(KeyA, SignatureA[3..]));
        Assert.False(Verify(KeyA, "v1,not base64"));
        Assert.False(Verify(KeyA, ""));
        Assert.False(Verify(KeyA, null));
        Assert.False(WebhookSignature.Verify(KeyA, null, "1798113600", SignatureA, Bytes, Sent));
        Assert.False(WebhookSignature.Verify(KeyA, "evt_other", "1798113600", SignatureA, Bytes, Sent));
        Assert.False(WebhookSignature.Verify(KeyA, Id, null, SignatureA, Bytes, Sent));
        foreach (var timestamp in new[] { "", "soon", "1798113600.0", "+1798113600", " 1798113600", "99999999999999999999" })
            Assert.False(WebhookSignature.Verify(KeyA, Id, timestamp, SignatureA, Bytes, Sent), timestamp);
        var altered = Bytes.ToArray();
        altered[^2] ^= 1;
        Assert.False(WebhookSignature.Verify(KeyA, Id, "1798113600", SignatureA, altered, Sent));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("AAECAwQFBgcICQoLDA0ODxAREhMUFRYXGBkaGxwdHh8=")]
    [InlineData("whsec_")]
    [InlineData("whsec_AAEC")]
    [InlineData("whsec_not base64 at all, but long enough")]
    public void Only_a_secret_of_thirty_two_bytes_is_a_secret(string? text) => Assert.Null(WebhookSignature.ParseSecret(text));

    private static bool Verify(byte[] key, string? header) =>
        WebhookSignature.Verify(key, Id, "1798113600", header, Bytes, Sent);
}
