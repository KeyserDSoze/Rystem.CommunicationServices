using System.Security.Cryptography;
using System.Text;
using Rystem.CommunicationServices.Business.Mail;
using Rystem.CommunicationServices.Business.Mail.Dns;
using Rystem.CommunicationServices.Infrastructures.Dns;
using Xunit;

namespace Rystem.CommunicationServices.Tests;

public sealed class DnsCredentialProtectorTests
{
    private const string Secret = "synthetic~client.secret-value";
    private static readonly byte[] Key = Enumerable.Range(1, 32).Select(x => (byte)x).ToArray();
    private static readonly DnsCredentialContext Context = new(Guid.NewGuid(), Guid.NewGuid(), DnsProviderKind.AzureDns,
        "/subscriptions/00000000-0000-4000-8000-000000000001/resourceGroups/rg/providers/Microsoft.Network/dnsZones/example.test",
        Guid.NewGuid(), Guid.NewGuid());

    [Fact]
    public void A_secret_opens_for_what_it_was_saved_for_and_is_never_in_the_clear()
    {
        using var protector = new DnsCredentialProtector("dns-kek-1", Key);
        var first = protector.Protect(Context, Secret);
        var second = protector.Protect(Context, Secret);
        Assert.Equal("dns-kek-1", first.KeyId);
        Assert.NotEqual(first.Envelope, second.Envelope);
        Assert.DoesNotContain(Secret, Encoding.UTF8.GetString(first.Envelope));
        Assert.DoesNotContain(Secret, first.ToString());
        Assert.Equal(Secret, protector.Unprotect(Context, first));
    }

    [Fact]
    public void Any_other_tenant_connection_zone_or_application_is_refused()
    {
        using var protector = new DnsCredentialProtector("dns-kek-1", Key);
        var saved = protector.Protect(Context, Secret);
        foreach (var other in new[]
        {
            Context with { TenantId = Guid.NewGuid() }, Context with { ConnectionId = Guid.NewGuid() },
            Context with { Provider = (DnsProviderKind)2 }, Context with { ZoneResource = Context.ZoneResource.Replace("example", "another") },
            Context with { DirectoryId = Guid.NewGuid() }, Context with { ApplicationId = Guid.NewGuid() }
        })
        {
            var failure = Assert.Throws<CryptographicException>(() => protector.Unprotect(other, saved));
            Assert.DoesNotContain(Secret, failure.ToString());
        }
    }

    [Fact]
    public void Tampering_a_wrong_key_and_another_key_id_are_refused()
    {
        using var protector = new DnsCredentialProtector("dns-kek-1", Key);
        var saved = protector.Protect(Context, Secret);
        for (var i = 0; i < saved.Envelope.Length; i++)
        {
            var changed = saved.Envelope.ToArray();
            changed[i] ^= 1;
            Assert.Throws<CryptographicException>(() => protector.Unprotect(Context, new(saved.KeyId, changed)));
        }
        Assert.Throws<CryptographicException>(() => protector.Unprotect(Context, new(saved.KeyId, saved.Envelope[..29])));
        using var sameId = new DnsCredentialProtector("dns-kek-1", Key.Reverse().ToArray());
        Assert.Throws<CryptographicException>(() => sameId.Unprotect(Context, saved));
        using var otherId = new DnsCredentialProtector("dns-kek-2", Key);
        Assert.Throws<CryptographicException>(() => otherId.Unprotect(Context, saved));
    }

    [Fact]
    public void Weak_keys_bad_identifiers_and_oversized_secrets_are_refused()
    {
        Assert.Throws<ArgumentException>(() => new DnsCredentialProtector("dns-kek-1", new byte[32]));
        Assert.Throws<ArgumentException>(() => new DnsCredentialProtector("dns-kek-1", new byte[16]));
        Assert.Throws<ArgumentException>(() => new DnsCredentialProtector("", Key));
        Assert.Throws<ArgumentException>(() => new DnsCredentialProtector("a b", Key));
        using var protector = new DnsCredentialProtector("dns-kek-1", Key);
        Assert.Throws<ArgumentException>(() => protector.Protect(Context, ""));
        var oversized = Assert.Throws<ArgumentException>(() => protector.Protect(Context, new string('s', 5000)));
        Assert.DoesNotContain("sssss", oversized.ToString());
    }
}
