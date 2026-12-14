using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.Configuration;
using Rystem.CommunicationServices.Applications.Email;
using Xunit;

namespace Rystem.CommunicationServices.Tests;

public sealed class MetricsCollectorTrustTests
{
    private static IConfiguration Settings(string? root,bool enabled=true)=>new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string,string?>
        {
            ["Telemetry:MetricsEnabled"]=enabled?"true":"false",
            ["Telemetry:MetricsCaBase64"]=root
        }).Build();

    private static X509Certificate2 Create(bool ca,int days=30)
    {
        using var key=RSA.Create(2048);
        var request=new CertificateRequest("CN=Synthetic metrics root",key,HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(ca,false,0,true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(ca?X509KeyUsageFlags.KeyCertSign:X509KeyUsageFlags.DigitalSignature,true));
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1),DateTimeOffset.UtcNow.AddDays(days));
    }

    [Fact]
    public void Default_and_disabled_keep_existing_system_trust()
    {
        Assert.Null(MetricsCollectorTrust.Load(Settings(null)));
        Assert.Null(MetricsCollectorTrust.Load(Settings("invalid",false)));
    }

    [Fact]
    public void Private_root_is_exclusive_and_preserves_standard_name_check()
    {
        using var original=Create(true);
        using var root=MetricsCollectorTrust.Load(Settings(Convert.ToBase64String(original.RawData)))!;
        Assert.False(root.HasPrivateKey);
        var options=MetricsCollectorTrust.Options(root);
        Assert.Null(options.RemoteCertificateValidationCallback);
        Assert.Equal(SslProtocols.Tls12|SslProtocols.Tls13,options.EnabledSslProtocols);
        var policy=options.CertificateChainPolicy!;
        Assert.Equal(X509ChainTrustMode.CustomRootTrust,policy.TrustMode);
        Assert.Equal(X509VerificationFlags.NoFlag,policy.VerificationFlags);
        Assert.True(policy.DisableCertificateDownloads);
        Assert.Single(policy.CustomTrustStore);
        Assert.Equal(root.Thumbprint,policy.CustomTrustStore[0].Thumbprint);
        Assert.Contains(policy.ApplicationPolicy.Cast<Oid>(),oid=>oid.Value=="1.3.6.1.5.5.7.3.1");
    }

    [Fact]
    public void Refuse_leaf_expiring_noncanonical_and_invalid_inputs()
    {
        using var leaf=Create(false);
        using var expiring=Create(true,2);
        using var valid=Create(true);
        foreach(var encoded in new[]{ "", "private-detail", Convert.ToBase64String(leaf.RawData),
            Convert.ToBase64String(expiring.RawData),Convert.ToBase64String(valid.RawData)+"\n"})
        {
            var error=Assert.Throws<InvalidOperationException>(()=>MetricsCollectorTrust.Load(Settings(encoded)));
            Assert.Equal("Private metrics trust anchor refused.",error.Message);
        }
    }
}
