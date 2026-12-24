using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging;
using Rystem.CommunicationServices.Business.Administration;

namespace Rystem.CommunicationServices.Infrastructures.Administration;

/// <summary>Encrypts TOTP secrets with the ASP.NET Data Protection key ring, which is kept outside the database.
/// The organization and account are part of the purpose, so a ciphertext copied to another account is unreadable.</summary>
public sealed class DataProtectionMfaSecretProtector(IDataProtectionProvider provider,
    ILogger<DataProtectionMfaSecretProtector> logger) : IMfaSecretProtector
{
    private const string Purpose = "Rystem.CommunicationServices.AdministratorSecondFactor.v1";

    public byte[] Protect(Guid tenantId, Guid administratorId, byte[] secret) =>
        Protector(tenantId, administratorId).Protect(secret);

    public byte[]? Unprotect(Guid tenantId, Guid administratorId, byte[] value)
    {
        try { return Protector(tenantId, administratorId).Unprotect(value); }
        catch (CryptographicException)
        {
            // No identifiers or exception details: the operator only needs to know where to look.
            logger.LogWarning("A second factor could not be read; check the Data Protection key ring.");
            return null;
        }
    }

    private IDataProtector Protector(Guid tenantId, Guid administratorId) =>
        provider.CreateProtector(Purpose, tenantId.ToString("N"), administratorId.ToString("N"));
}
