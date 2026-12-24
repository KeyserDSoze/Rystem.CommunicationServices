using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Rystem.CommunicationServices.Business.Mail;
using Rystem.CommunicationServices.Domains.Mail;
using Rystem.CommunicationServices.Infrastructures.Mail;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Mail;

public sealed class TransportCredentialProtectorTests
{
    private static readonly byte[] Key = RandomNumberGenerator.GetBytes(32);
    private static readonly RelayCredentialContext Context =
        new(Guid.NewGuid(), 3, "smtp.example.com", 587, RelayTlsMode.StartTls, "user@example.com");
    private const string Password = "synthetic-relay-password è";

    [Fact]
    public void A_password_round_trips_without_appearing_in_the_envelope()
    {
        using var protector = new TransportCredentialProtector("relay-v1", Key);
        var first = protector.Protect(Context, Password);
        var second = protector.Protect(Context, Password);

        Assert.Equal("relay-v1", first.KeyId);
        Assert.Equal(Password, protector.Unprotect(Context, first));
        Assert.Equal(1, first.Envelope[0]);
        Assert.NotEqual(first.Envelope, second.Envelope);
        Assert.DoesNotContain("synthetic", Encoding.UTF8.GetString(first.Envelope), StringComparison.Ordinal);
        foreach (var text in new[] { first.ToString(), Context.ToString(), JsonSerializer.Serialize(protector) })
            Assert.DoesNotContain("example.com", text, StringComparison.Ordinal);
    }

    public static TheoryData<RelayCredentialContext> OtherContexts => new()
    {
        Context with { Owner = Guid.NewGuid() },
        Context with { Owner = RelayCredentialContext.Platform },
        Context with { Revision = 4 },
        Context with { Host = "smtp.example.net" },
        Context with { Port = 465 },
        Context with { Tls = RelayTlsMode.ImplicitTls },
        Context with { Username = "other@example.com" },
        // Field boundaries are part of the binding.
        Context with { Host = "smtp.example.comuser", Username = "@example.com" }
    };

    [Theory]
    [MemberData(nameof(OtherContexts))]
    public void Another_owner_destination_or_revision_cannot_read_it(RelayCredentialContext other)
    {
        using var protector = new TransportCredentialProtector("relay-v1", Key);
        var stored = protector.Protect(Context, Password);
        Assert.ThrowsAny<CryptographicException>(() => protector.Unprotect(other, stored));
    }

    [Fact]
    public void Tampered_truncated_or_foreign_key_envelopes_are_refused()
    {
        using var protector = new TransportCredentialProtector("relay-v1", Key);
        var stored = protector.Protect(Context, Password);
        foreach (var index in new[] { 0, 1, 13, stored.Envelope.Length - 1 })
        {
            var changed = stored.Envelope.ToArray();
            changed[index] ^= 1;
            Assert.ThrowsAny<CryptographicException>(() => protector.Unprotect(Context, stored with { Envelope = changed }));
        }
        Assert.ThrowsAny<CryptographicException>(() => protector.Unprotect(Context, stored with { Envelope = stored.Envelope[..20] }));
        Assert.ThrowsAny<CryptographicException>(() => protector.Unprotect(Context, stored with { KeyId = "relay-v2" }));
        using var rotated = new TransportCredentialProtector("relay-v1", RandomNumberGenerator.GetBytes(32));
        Assert.ThrowsAny<CryptographicException>(() => rotated.Unprotect(Context, stored));
    }

    [Theory]
    [InlineData("", 32)]
    [InlineData("bad id", 32)]
    [InlineData("relay-v1", 31)]
    public void A_key_must_be_named_and_256_bits(string id, int length) =>
        Assert.ThrowsAny<ArgumentException>(() => new TransportCredentialProtector(id, RandomNumberGenerator.GetBytes(length)));
}
