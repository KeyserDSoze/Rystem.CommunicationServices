using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Rystem.CommunicationServices.Domains.Email;
using Rystem.CommunicationServices.Infrastructures.Email;
using Xunit;

namespace Rystem.CommunicationServices.Tests;

public sealed class DkimKeyProtectorTests
{
    private static DkimKeyIdentity Identity() => new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "mail.example.net");

    [Fact]
    public void Generated_key_round_trips_and_public_txt_verifies_signature()
    {
        var identity = Identity();
        var secret = RandomNumberGenerator.GetBytes(32);
        using var protector = new DkimKeyProtector("key-2026", secret);
        var key = protector.Generate(identity);
        Assert.Equal("s" + identity.KeyId.ToString("N"), key.PublicKey.Identity.Selector);
        Assert.Equal(identity.Selector + "._domainkey.mail.example.net", identity.TxtName);
        Assert.Equal(key.PublicKey.TxtValue, string.Concat(key.PublicKey.TxtSegments));
        Assert.All(key.PublicKey.TxtSegments, segment => Assert.InRange(Encoding.ASCII.GetByteCount(segment), 1, 255));
        Assert.StartsWith("v=DKIM1; k=rsa; h=sha256; p=", key.PublicKey.TxtValue);
        using var publicRsa = RSA.Create();
        var der = Convert.FromBase64String(key.PublicKey.PublicKey);
        publicRsa.ImportRSAPublicKey(der, out var read);
        Assert.Equal(der.Length, read);
        Assert.Equal(2048, publicRsa.KeySize);
        // Recreate the protector and record as a persistence round trip, not an actual database test.
        using var restarted = new DkimKeyProtector("key-2026", secret);
        using var privateRsa = restarted.Open(new DkimProtectedKey(key.PublicKey, key.WrappingKeyId, key.Envelope), identity);
        var data = Encoding.ASCII.GetBytes("test signature payload");
        var signature = privateRsa.SignData(data, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        Assert.True(publicRsa.VerifyData(data, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
        Assert.False(publicRsa.VerifyData(new byte[] { 1, 2, 3 }, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
        var json = JsonSerializer.Serialize(key);
        Assert.DoesNotContain("Envelope", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(Convert.ToBase64String(key.Envelope), json);
        Assert.DoesNotContain(Convert.ToBase64String(secret), json);
    }

    [Fact]
    public void Wrong_identity_wrapping_key_and_mutated_envelope_fail_closed()
    {
        var identity = Identity();
        using var protector = new DkimKeyProtector("key-1", RandomNumberGenerator.GetBytes(32));
        var key = protector.Generate(identity);
        foreach (var other in new[] {
            identity with { TenantId = Guid.NewGuid() }, identity with { DomainId = Guid.NewGuid() },
            identity with { KeyId = Guid.NewGuid() }, identity with { DomainName = "other.example.net" } })
        {
            Assert.Throws<CryptographicException>(() => protector.Open(key, other));
            Assert.Throws<CryptographicException>(() => protector.Open(
                new DkimProtectedKey(key.PublicKey with { Identity = other }, key.WrappingKeyId, key.Envelope), other));
        }
        using var wrong = new DkimKeyProtector("key-1", RandomNumberGenerator.GetBytes(32));
        Assert.Throws<CryptographicException>(() => wrong.Open(key, identity));
        Assert.Throws<CryptographicException>(() => protector.Open(
            new DkimProtectedKey(key.PublicKey, "key-2", key.Envelope), identity));
        var modifiedPublic = key.PublicKey with { PublicKey = Convert.ToBase64String([1, 2, 3]) };
        Assert.Throws<CryptographicException>(() => protector.Open(
            new DkimProtectedKey(modifiedPublic, key.WrappingKeyId, key.Envelope), identity));
        foreach (var offset in new[] { 0, 1, 13, key.Envelope.Length - 1 })
        {
            var tampered = key.Envelope.ToArray();
            tampered[offset] ^= 1;
            Assert.Throws<CryptographicException>(() => protector.Open(
                new DkimProtectedKey(key.PublicKey, key.WrappingKeyId, tampered), identity));
        }
        Assert.Throws<CryptographicException>(() => protector.Open(
            new DkimProtectedKey(key.PublicKey, key.WrappingKeyId, [1, 2, 3]), identity));
    }

    [Fact]
    public void New_keys_have_distinct_selectors_and_material()
    {
        var identity = Identity();
        using var protector = new DkimKeyProtector("key-1", RandomNumberGenerator.GetBytes(32));
        var first = protector.Generate(identity);
        var second = protector.Generate(identity with { KeyId = Guid.NewGuid() });
        Assert.NotEqual(first.PublicKey.Identity.Selector, second.PublicKey.Identity.Selector);
        Assert.NotEqual(first.PublicKey.PublicKey, second.PublicKey.PublicKey);
        Assert.False(first.Envelope.SequenceEqual(second.Envelope));
    }

    [Fact]
    public void Protector_owns_wrapping_key_copy_and_envelope_is_defensively_copied()
    {
        var identity = Identity();
        var secret = RandomNumberGenerator.GetBytes(32);
        var original = secret.ToArray();
        using var protector = new DkimKeyProtector("key-1", secret);
        CryptographicOperations.ZeroMemory(secret);
        var first = protector.Generate(identity);
        var second = protector.Generate(identity with { KeyId = Guid.NewGuid() });
        Assert.False(first.Envelope.AsSpan(1, 12).SequenceEqual(second.Envelope.AsSpan(1, 12)));
        var bytes = first.Envelope;
        var copy = new DkimProtectedKey(first.PublicKey, first.WrappingKeyId, bytes);
        Array.Clear(bytes);
        var exposed = copy.Envelope;
        Array.Clear(exposed);
        using var restarted = new DkimKeyProtector("key-1", original);
        using var rsa = restarted.Open(copy, identity);
        Assert.Equal(2048, rsa.KeySize);
        CryptographicOperations.ZeroMemory(original);
    }

    [Fact]
    public void Invalid_context_and_wrapping_key_configuration_are_rejected()
    {
        Assert.Throws<ArgumentException>(() => new DkimKeyProtector("key-1", new byte[31]));
        Assert.Throws<ArgumentException>(() => new DkimKeyProtector("key-1", new byte[32]));
        Assert.Throws<ArgumentException>(() => new DkimKeyProtector("bad\nkey", RandomNumberGenerator.GetBytes(32)));
        using var protector = new DkimKeyProtector("key-1", RandomNumberGenerator.GetBytes(32));
        var identity = Identity();
        Assert.Throws<ArgumentException>(() => protector.Generate(identity with { TenantId = Guid.Empty }));
        Assert.Throws<ArgumentException>(() => protector.Generate(identity with { DomainId = Guid.Empty }));
        Assert.Throws<ArgumentException>(() => protector.Generate(identity with { KeyId = Guid.Empty }));
        Assert.Throws<ArgumentException>(() => protector.Generate(identity with { DomainName = "MAIL.example.net" }));
        Assert.Throws<ArgumentException>(() => protector.Generate(identity with { DomainName = string.Join(".", Enumerable.Repeat(new string('a', 60), 3)) + "." + new string('b', 30) + ".net" }));
        protector.Dispose();
        Assert.Throws<ObjectDisposedException>(() => protector.Generate(identity));
    }
}
