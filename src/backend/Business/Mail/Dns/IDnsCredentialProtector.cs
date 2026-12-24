using Rystem.CommunicationServices.Business.Mail;

namespace Rystem.CommunicationServices.Business.Mail.Dns;

public enum DnsProviderKind { AzureDns = 1, Cloudflare = 2, Route53 = 3, GoogleCloudDns = 4 }

/// <summary>What a stored provider secret belongs to: it opens for nothing else.</summary>
public sealed record DnsCredentialContext(Guid TenantId, Guid ConnectionId, DnsProviderKind Provider, string ZoneResource,
    Guid DirectoryId, Guid ApplicationId);

public interface IDnsCredentialProtector
{
    ProtectedCredential Protect(DnsCredentialContext context, string secret);
    string Unprotect(DnsCredentialContext context, ProtectedCredential credential);
}
