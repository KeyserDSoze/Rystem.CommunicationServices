using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Rystem.CommunicationServices.Applications.Administration;
using Xunit;

namespace Rystem.CommunicationServices.Applications.Tests;

public sealed class KeyRingStartupVerificationTests
{
    [Fact]
    public void DisabledGateDoesNotResolveProvider()
    {
        var config=new ConfigurationBuilder().AddInMemoryCollection().Build();
        using var services=new ServiceCollection().BuildServiceProvider();
        KeyRingStartupVerification.VerifyIfEnabled(services,config);
        config["DataProtection:VerifyOnStartup"]="true";
        Assert.Throws<InvalidOperationException>(()=>KeyRingStartupVerification.VerifyIfEnabled(services,config));
        config["DataProtection:Mode"]="AzureBlobKeyVault";
        config["Administration:Enabled"]="false";
        Assert.Throws<InvalidOperationException>(()=>KeyRingStartupVerification.VerifyIfEnabled(services,config));
    }

    [Fact]
    public void SyntheticRoundtripAndRedactedFailure()
    {
        KeyRingStartupVerification.Verify(new EphemeralDataProtectionProvider());
        var failure=Assert.Throws<InvalidOperationException>(()=>KeyRingStartupVerification.Verify(new FailingProvider()));
        Assert.Equal("Persistent Data Protection startup verification failed.",failure.Message);
        Assert.Null(failure.InnerException);
    }

    private sealed class FailingProvider:IDataProtectionProvider
    {
        public IDataProtector CreateProtector(string purpose)=>throw new InvalidOperationException("synthetic private detail");
    }
}
