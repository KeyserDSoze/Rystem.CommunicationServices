using Microsoft.AspNetCore.DataProtection;
using System.Security.Cryptography;

namespace Rystem.CommunicationServices.Applications.Administration;

/// <summary>Opt-in startup roundtrip. May initialize a new key in the configured persistent ring.</summary>
public static class KeyRingStartupVerification
{
    public static void VerifyIfEnabled(IServiceProvider services,IConfiguration config)
    {
        if(!config.GetValue<bool>("DataProtection:VerifyOnStartup")) return;
        if(!config.GetValue("Administration:Enabled",true) ||
            config["DataProtection:Mode"] is not ("AzureBlobKeyVault" or "FileCertificate"))
            throw new InvalidOperationException("Startup key-ring verification requires explicit persistent Data Protection.");
        Verify(services.GetRequiredService<IDataProtectionProvider>());
    }

    public static void Verify(IDataProtectionProvider provider)
    {
        byte[]? challenge=null, protectedValue=null, recovered=null;
        try
        {
            challenge=RandomNumberGenerator.GetBytes(32);
            var protector=provider.CreateProtector("Rystem.CommunicationServices.KeyRingStartupVerification.v1");
            protectedValue=protector.Protect(challenge);
            recovered=protector.Unprotect(protectedValue);
            if(!CryptographicOperations.FixedTimeEquals(challenge,recovered))
                throw new InvalidOperationException();
        }
        catch(Exception)
        {
            // Provider details, key identifiers and challenge bytes are never
            // included in this exception. SDK/host diagnostic policy is separate.
            throw new InvalidOperationException("Persistent Data Protection startup verification failed.");
        }
        finally
        {
            if(challenge is not null) CryptographicOperations.ZeroMemory(challenge);
            if(protectedValue is not null) CryptographicOperations.ZeroMemory(protectedValue);
            if(recovered is not null) CryptographicOperations.ZeroMemory(recovered);
        }
    }
}
