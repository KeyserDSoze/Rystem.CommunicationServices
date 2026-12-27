using System.Security.Cryptography;
using Rystem.CommunicationServices.Business.Mail;
using Rystem.CommunicationServices.Infrastructures.Mail;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Mail;

/// <summary>Signing secrets are kept encrypted and bound to their endpoint (003-FR-009).</summary>
public sealed class WebhookSecretProtectorTests
{
    private static readonly byte[] Key = Enumerable.Range(1, 32).Select(x => (byte)x).ToArray();
    private static readonly byte[] Secret = Enumerable.Range(100, 32).Select(x => (byte)x).ToArray();
    private static readonly WebhookSecretContext Context = new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());

    [Fact]
    public void A_secret_is_read_back_only_with_its_key_and_its_place()
    {
        using var protector = new WebhookSecretProtector("k1", Key);
        var protectedSecret = protector.Protect(Context, Secret);
        Assert.Equal("k1", protectedSecret.KeyId);
        Assert.Equal(Secret, protector.Unprotect(Context, protectedSecret));
        Assert.NotEqual(protectedSecret.Envelope, protector.Protect(Context, Secret).Envelope);
        Assert.True(protectedSecret.Envelope.AsSpan().IndexOf(Secret.AsSpan(0, 8)) < 0);
        foreach (var other in new[]
        {
            Context with { TenantId = Guid.NewGuid() }, Context with { EndpointId = Guid.NewGuid() },
            Context with { SecretId = Guid.NewGuid() }
        })
            Assert.Throws<CryptographicException>(() => protector.Unprotect(other, protectedSecret));
        using var rotated = new WebhookSecretProtector("k2", Key);
        Assert.Throws<CryptographicException>(() => rotated.Unprotect(Context, protectedSecret));
        using var wrong = new WebhookSecretProtector("k1", Secret);
        Assert.Throws<CryptographicException>(() => wrong.Unprotect(Context, protectedSecret));
    }

    [Fact]
    public void A_changed_envelope_is_refused()
    {
        using var protector = new WebhookSecretProtector("k1", Key);
        var protectedSecret = protector.Protect(Context, Secret);
        for (var index = 0; index < protectedSecret.Envelope.Length; index += 7)
        {
            var envelope = protectedSecret.Envelope.ToArray();
            envelope[index] ^= 1;
            Assert.Throws<CryptographicException>(() => protector.Unprotect(Context, protectedSecret with { Envelope = envelope }));
        }
        Assert.Throws<CryptographicException>(() => protector.Unprotect(Context, protectedSecret with { Envelope = [] }));
        Assert.Throws<CryptographicException>(() =>
            protector.Unprotect(Context, protectedSecret with { Envelope = new byte[5000] }));
    }

    [Theory]
    [InlineData("", 32)]
    [InlineData("k 1", 32)]
    [InlineData("k1", 16)]
    public void The_wrapping_key_is_a_named_256_bit_key(string keyId, int bytes) =>
        Assert.Throws<ArgumentException>(() => new WebhookSecretProtector(keyId,
            Enumerable.Range(1, bytes).Select(x => (byte)x).ToArray()));

    [Fact]
    public void A_key_of_zeros_is_refused_and_only_a_signing_secret_is_protected()
    {
        Assert.Throws<ArgumentException>(() => new WebhookSecretProtector("k1", new byte[32]));
        using var protector = new WebhookSecretProtector("k1", Key);
        Assert.Throws<ArgumentException>(() => protector.Protect(Context, new byte[31]));
    }
}
