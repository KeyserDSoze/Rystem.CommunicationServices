using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Rystem.CommunicationServices.Applications.Administration;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Xunit;

namespace Rystem.CommunicationServices.Applications.Tests;

public sealed class PersistentDataProtectionTests
{
    [Fact]
    public void DefaultIsUnchangedAndUnknownModeFails()
    {
        var config=new ConfigurationBuilder().AddInMemoryCollection().Build();
        Assert.Null(PersistentDataProtection.Configure(new ServiceCollection(),config));
        config["DataProtection:Mode"]="unknown";
        Assert.Throws<InvalidOperationException>(()=>PersistentDataProtection.Configure(new ServiceCollection(),config));
    }

    [Fact]
    public void PrivateRingSurvivesServiceProviderRecreation()
    {
        if(!OperatingSystem.IsLinux()) return;
        var root=Directory.CreateTempSubdirectory("rystem-dp-");
        try
        {
            var ring=Directory.CreateDirectory(Path.Combine(root.FullName,"ring"),
                UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute);
            using var rsa=RSA.Create(2048);
            var request=new CertificateRequest("CN=synthetic-dp",rsa,HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1);
            using var generated=request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1),DateTimeOffset.UtcNow.AddDays(30));
            var path=Path.Combine(root.FullName,"wrapping.pfx");
            File.WriteAllBytes(path,generated.Export(X509ContentType.Pfx,"synthetic-pass"));
            File.SetUnixFileMode(path,UnixFileMode.UserRead|UnixFileMode.UserWrite);
            var config=new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>
            {
                ["DataProtection:Mode"]="FileCertificate",["DataProtection:ApplicationName"]="rystem-synthetic",
                ["DataProtection:Directory"]=ring.FullName,["DataProtection:CertificatePath"]=path,
                ["DataProtection:CertificatePassword"]="synthetic-pass"
            }).Build();
            string protectedValue;
            var first=new ServiceCollection();
            first.AddLogging();
            using(var certificate=PersistentDataProtection.Configure(first,config))
            using(var provider=first.BuildServiceProvider())
                protectedValue=provider.GetRequiredService<IDataProtectionProvider>().CreateProtector("synthetic").Protect("synthetic-value");
            Assert.NotEmpty(ring.GetFiles("key-*.xml"));
            Assert.All(ring.GetFiles("key-*.xml"),file=>Assert.Contains("encryptedSecret",File.ReadAllText(file.FullName)));
            var second=new ServiceCollection();
            second.AddLogging();
            using(var certificate=PersistentDataProtection.Configure(second,config))
            using(var provider=second.BuildServiceProvider())
                Assert.Equal("synthetic-value",provider.GetRequiredService<IDataProtectionProvider>().CreateProtector("synthetic").Unprotect(protectedValue));
            config["DataProtection:CertificatePassword"]="wrong";
            Assert.Throws<InvalidOperationException>(()=>PersistentDataProtection.Configure(new ServiceCollection(),config));
        }
        finally {root.Delete(recursive:true);}
    }
}
