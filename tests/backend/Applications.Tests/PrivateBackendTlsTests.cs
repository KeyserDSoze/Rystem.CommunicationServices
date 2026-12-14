using Microsoft.Extensions.Configuration;
using Microsoft.AspNetCore.Builder;
using Rystem.CommunicationServices.Applications.Administration;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Xunit;

namespace Rystem.CommunicationServices.Applications.Tests;

public sealed class PrivateBackendTlsTests
{
    private static IConfiguration Config()
    {
        using var rsa=RSA.Create(2048);
        var req=new CertificateRequest("CN=synthetic.internal",rsa,HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1);
        var san=new SubjectAlternativeNameBuilder();
        san.AddDnsName("synthetic.internal");
        req.CertificateExtensions.Add(san.Build());
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false,false,0,true));
        req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new("1.3.6.1.5.5.7.3.1") },true));
        using var cert=req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1),DateTimeOffset.UtcNow.AddDays(30));
        return new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>
        {
            ["BackendTls:Mode"]="ExplicitPfx",["BackendTls:Host"]="synthetic.internal",
            ["BackendTls:PfxBase64"]=Convert.ToBase64String(cert.Export(X509ContentType.Pfx,"synthetic-password")),
            ["BackendTls:Password"]="synthetic-password"
        }).Build();
    }

    [Fact]
    public void ExactSanAndPrivateKeyRequired()
    {
        var config=Config();
        using var cert=PrivateBackendTls.Load(config);
        Assert.True(cert.HasPrivateKey);
        config["BackendTls:Host"]="wrong.internal";
        Assert.Throws<InvalidOperationException>(()=>PrivateBackendTls.Load(config));
        config["BackendTls:Host"]="synthetic.internal";
        config["BackendTls:Password"]="wrong";
        var failure=Assert.Throws<InvalidOperationException>(()=>PrivateBackendTls.Load(config));
        Assert.Null(failure.InnerException);
    }

    [Fact]
    public void ConflictingListenerFailsBeforeCertificateLoad()
    {
        var builder=WebApplication.CreateBuilder();
        builder.Configuration["BackendTls:Mode"]="ExplicitPfx";
        builder.Configuration["Kestrel:Endpoints:Other:Url"]="http://0.0.0.0:8080";
        Assert.Throws<InvalidOperationException>(()=>PrivateBackendTls.Configure(builder));
    }
}
