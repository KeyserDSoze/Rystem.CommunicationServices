using System.Text;
using Rystem.CommunicationServices.Domains.Marketplace;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Marketplace;

/// <summary>The hub's signature over time, event ID, event type and raw body (013-AC-03).</summary>
public sealed class WebhookSignatureTests
{
    private const string Secret = "test-signing-secret-0123456789abcdef";
    private const string Id = "0b8c7c5a-3f0e-4a53-9a2e-6a2f1c3d4e5f", Type = "landing.submitted";
    private const string Body = "{\"tenant\":{\"tenantName\":\"Città\"}}";
    // Computed outside this code, with HMAC-SHA256 over "1800000000.{id}.{type}.{body}".
    private const string Header = "t=1800000000,v1=7a7b815935c13b561dbd28f459f429d82a35db4f82233b4d185fbf294f490efd";
    private static readonly DateTimeOffset Signed = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);
    private static readonly byte[] Raw = Encoding.UTF8.GetBytes(Body);

    private static bool Verify(string? header = Header, string? id = Id, string? type = Type, byte[]? body = null,
        DateTimeOffset? now = null, string secret = Secret) =>
        WebhookSignature.Verify(secret, header, id, type, body ?? Raw, now ?? Signed);

    [Fact]
    public void The_hub_signature_of_the_exact_request_is_accepted() => Assert.True(Verify());

    [Theory]
    [InlineData(-300)]
    [InlineData(300)]
    public void Five_minutes_either_way_are_accepted(int seconds) => Assert.True(Verify(now: Signed.AddSeconds(seconds)));

    [Theory]
    [InlineData(-301)]
    [InlineData(301)]
    public void An_older_or_newer_time_is_refused(int seconds) => Assert.False(Verify(now: Signed.AddSeconds(seconds)));

    [Fact]
    public void Anything_that_differs_from_what_was_signed_is_refused()
    {
        Assert.False(Verify(secret: Secret + "x"));
        Assert.False(Verify(id: Id.Replace('0', '1')));
        Assert.False(Verify(type: "subscription.activated"));
        Assert.False(Verify(body: Encoding.UTF8.GetBytes(Body + " ")));
        Assert.False(Verify(header: Header.Replace("t=1800000000", "t=1800000001")));
        Assert.False(Verify(header: Header[..^1] + "e"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("v1=7a7b815935c13b561dbd28f459f429d82a35db4f82233b4d185fbf294f490efd")]
    [InlineData("t=1800000000")]
    [InlineData("t=1800000000,v1=")]
    [InlineData("t=1800000000,v1=zz")]
    [InlineData("t=1800000000,v1=7a7b")]
    [InlineData("t=abc,v1=7a7b815935c13b561dbd28f459f429d82a35db4f82233b4d185fbf294f490efd")]
    [InlineData("t=99999999999999999999,v1=7a7b815935c13b561dbd28f459f429d82a35db4f82233b4d185fbf294f490efd")]
    [InlineData("t=1800000000,v1=7a7b815935c13b561dbd28f459f429d82a35db4f82233b4d185fbf294f490efd,v1=00")]
    public void A_malformed_header_is_refused(string? header) => Assert.False(Verify(header: header));

    [Fact]
    public void A_missing_event_ID_or_type_is_refused()
    {
        Assert.False(Verify(id: null));
        Assert.False(Verify(type: ""));
    }

    [Fact]
    public void The_static_key_is_compared_whole()
    {
        Assert.True(WebhookSignature.SameKey("key-value-000000000000000000000000", "key-value-000000000000000000000000"));
        Assert.False(WebhookSignature.SameKey("key-value-000000000000000000000000", "key-value-00000000000000000000000"));
        Assert.False(WebhookSignature.SameKey("key-value-000000000000000000000000", null));
        Assert.False(WebhookSignature.SameKey("key-value-000000000000000000000000", ""));
    }
}
