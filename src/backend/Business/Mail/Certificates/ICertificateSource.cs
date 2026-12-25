using System.Net.Security;

namespace Rystem.CommunicationServices.Business.Mail.Certificates;

public enum CertificateUsage { Web, Mx, Submission, Imap }

/// <param name="Generation">Identifies the material; it changes when the certificate or key does.</param>
public sealed record ServerCertificate(string HostName, SslStreamCertificateContext Context, string Generation,
    DateTimeOffset NotBefore, DateTimeOffset NotAfter);

/// <summary>The certificates of this node's TLS listeners (006-FR-001).</summary>
public interface ICertificateSource
{
    /// <summary>Memory only and non-blocking. The server name is untrusted; none or an unknown one selects the default
    /// host of the usage. Null only when nothing is loaded.</summary>
    ServerCertificate? Select(CertificateUsage usage, string? serverName);
}
