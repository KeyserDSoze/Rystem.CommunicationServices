using System.Security.Cryptography;
using Rystem.CommunicationServices.Infrastructures.Certificates;
using Xunit;

namespace Rystem.CommunicationServices.Tests;

public sealed class CertificateValidatorTests : IDisposable
{
    private const string Host = "mx.platform.test";
    private readonly SyntheticAuthority authority = new();

    public void Dispose() => authority.Dispose();

    private static CertificateCheck Load(string chain, string key, string host = Host) =>
        CertificateValidator.Load(chain, key, null, host, DateTimeOffset.UtcNow);

    [Fact]
    public void A_server_certificate_with_its_chain_and_key_is_accepted()
    {
        var (chain, key) = authority.Issue([Host, "other.platform.test"]);
        var check = Load(chain, key);
        Assert.Null(check.Error);
        Assert.True(check.Leaf!.HasPrivateKey);
        Assert.Single(check.Intermediates);
        Assert.Null(Load(chain, key, "MX.Platform.Test").Error);
    }

    [Theory]
    [InlineData(256)]
    [InlineData(384)]
    public void Elliptic_curve_keys_p256_and_p384_are_accepted(int size)
    {
        var (chain, key) = authority.Issue([Host], curve: size == 256 ? ECCurve.NamedCurves.nistP256 : ECCurve.NamedCurves.nistP384);
        Assert.Null(Load(chain, key).Error);
    }

    [Fact]
    public void An_encrypted_key_is_opened_with_its_password()
    {
        var (chain, plain) = authority.Issue([Host]);
        using var rsa = RSA.Create();
        rsa.ImportFromPem(plain);
        var encrypted = rsa.ExportEncryptedPkcs8PrivateKeyPem("synthetic-password",
            new PbeParameters(PbeEncryptionAlgorithm.Aes256Cbc, HashAlgorithmName.SHA256, 1000));
        Assert.Null(CertificateValidator.Load(chain, encrypted, "synthetic-password", Host, DateTimeOffset.UtcNow).Error);
        Assert.Equal("key_mismatch",
            CertificateValidator.Load(chain, encrypted, "wrong", Host, DateTimeOffset.UtcNow).Error);
    }

    [Fact]
    public void Each_defect_is_refused_with_its_reason()
    {
        var (chain, key) = authority.Issue([Host]);
        var (_, otherKey) = authority.Issue([Host]);
        using var stranger = new SyntheticAuthority();
        var leafOnly = chain[..chain.IndexOf("-----BEGIN CERTIFICATE-----", 10, StringComparison.Ordinal)];
        var past = DateTimeOffset.UtcNow.AddDays(-10);
        var future = DateTimeOffset.UtcNow.AddDays(3);
        (string Chain, string Key) Issue(Func<(string, string)> issue) => issue();

        Assert.Equal("unreadable", Load("not a certificate", key).Error);
        Assert.Equal("key_mismatch", Load(chain, otherKey).Error);
        Assert.Equal("key_mismatch", Load(chain, "not a key").Error);
        Assert.Equal("name_mismatch", Load(chain, key, "other.platform.test").Error);
        var wildcard = Issue(() => authority.Issue(["*.platform.test"]));
        Assert.Equal("name_mismatch", Load(wildcard.Chain, wildcard.Key).Error);
        var client = Issue(() => authority.Issue([Host], serverAuth: false, clientAuth: true));
        Assert.Equal("usage", Load(client.Chain, client.Key).Error);
        var none = Issue(() => authority.Issue([Host], usage: false));
        Assert.Equal("usage", Load(none.Chain, none.Key).Error);
        var ca = Issue(() => authority.Issue([Host], isAuthority: true));
        Assert.Equal("is_ca", Load(ca.Chain, ca.Key).Error);
        var expired = Issue(() => authority.Issue([Host], past.AddDays(-30), past));
        Assert.Equal("expired", Load(expired.Chain, expired.Key).Error);
        var early = Issue(() => authority.Issue([Host], future, future.AddDays(30)));
        Assert.Equal("not_yet_valid", Load(early.Chain, early.Key).Error);
        var weak = Issue(() => authority.Issue([Host], rsaBits: 1024));
        Assert.Equal("weak_key", Load(weak.Chain, weak.Key).Error);
        var curve = Issue(() => authority.Issue([Host], curve: ECCurve.NamedCurves.nistP521));
        Assert.Equal("weak_key", Load(curve.Chain, curve.Key).Error);
        // The file's second certificate did not sign the first.
        Assert.Equal("broken_chain", Load(leafOnly + stranger.Intermediate.ExportCertificatePem() + "\n", key).Error);
    }
}
