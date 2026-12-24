namespace Rystem.CommunicationServices.Business.Administration;

/// <summary>Encryption with key material held outside the database, bound to one account.</summary>
public interface IMfaSecretProtector
{
    byte[] Protect(Guid tenantId, Guid administratorId, byte[] secret);
    /// <summary>Null when the value cannot be read with this account and key ring.</summary>
    byte[]? Unprotect(Guid tenantId, Guid administratorId, byte[] value);
}
