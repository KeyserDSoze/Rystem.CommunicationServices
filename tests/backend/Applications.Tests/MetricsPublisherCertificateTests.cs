using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.Configuration;
using Rystem.CommunicationServices.Applications.Email;
using Xunit;

namespace Rystem.CommunicationServices.Tests;

public sealed class MetricsPublisherCertificateTests
{
    private const string Password="synthetic-pfx-password";
    private static IConfiguration Settings(string? pfx,string? password,bool enabled=true)=>new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string,string?>
        {
            ["Telemetry:MetricsEnabled"]=enabled?"true":"false",
            ["Telemetry:ClientPfxBase64"]=pfx,
            ["Telemetry:ClientPfxPassword"]=password
        }).Build();

    private static X509Certificate2 Create(bool ca,string eku,int days=30)
    {
        using var key=RSA.Create(2048);
        var request=new CertificateRequest("CN=Synthetic metrics certificate",key,HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(ca,false,0,true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(ca?X509KeyUsageFlags.KeyCertSign:X509KeyUsageFlags.DigitalSignature,true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new Oid(eku) },true));
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1),DateTimeOffset.UtcNow.AddDays(days));
    }

    private static string Encode(X509Certificate2 cert)=>Convert.ToBase64String(cert.Export(X509ContentType.Pkcs12,Password));

    [Fact]
    public void Disabled_or_unconfigured_is_not_mutual_tls()
    {
        Assert.Null(MetricsPublisherCertificate.Load(Settings(null,null),null));
        Assert.Null(MetricsPublisherCertificate.Load(Settings("invalid","invalid",false),null));
    }

    [Fact]
    public void Explicit_client_credential_requires_private_server_trust()
    {
        using var root=Create(true,"1.3.6.1.5.5.7.3.1");
        using var leaf=Create(false,"1.3.6.1.5.5.7.3.2");
        var encoded=Encode(leaf);
        Assert.Throws<InvalidOperationException>(()=>MetricsPublisherCertificate.Load(Settings(encoded,Password),null));
        using var loaded=MetricsPublisherCertificate.Load(Settings(encoded,Password),root)!;
        Assert.True(loaded.HasPrivateKey);
        Assert.Equal(leaf.Thumbprint,loaded.Thumbprint);
    }

    [Fact]
    public void Reject_invalid_partial_wrong_usage_and_expiring_without_detail()
    {
        using var root=Create(true,"1.3.6.1.5.5.7.3.1");
        using var server=Create(false,"1.3.6.1.5.5.7.3.1");
        using var client=Create(false,"1.3.6.1.5.5.7.3.2");
        using var expiring=Create(false,"1.3.6.1.5.5.7.3.2",2);
        foreach(var config in new[] { Settings("private-detail",Password), Settings(Encode(client),null),
            Settings(null,Password), Settings(Encode(client),"wrong"), Settings(Encode(server),Password),
            Settings(Encode(root),Password), Settings(Encode(expiring),Password),
            Settings(Encode(client)+"\n",Password) })
        {
            var error=Assert.Throws<InvalidOperationException>(()=>MetricsPublisherCertificate.Load(config,root));
            Assert.Equal("Private metrics publisher certificate refused.",error.Message);
        }
    }
}
