using Rystem.CommunicationServices.Domains.Mail;

namespace Rystem.CommunicationServices.Business.Mail;

/// <summary>Everything a stored relay password is bound to (002-FR-006).</summary>
public sealed record RelayCredentialContext(Guid Owner, long Revision, string Host, int Port, RelayTlsMode Tls, string Username)
{
    /// <summary>Owner of the platform relay; no tenant has this identifier.</summary>
    public static readonly Guid Platform = Guid.Empty;
    public override string ToString() => "RelayCredentialContext [redacted]";
}

public sealed record ProtectedCredential(string KeyId, byte[] Envelope)
{
    public override string ToString() => "ProtectedCredential [redacted]";
}

public interface ITransportCredentialProtector
{
    ProtectedCredential Protect(RelayCredentialContext context, string password);
    /// <exception cref="System.Security.Cryptography.CryptographicException">Wrong context, key or data.</exception>
    string Unprotect(RelayCredentialContext context, ProtectedCredential credential);
}
