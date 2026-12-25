using System.Net.Security;
using System.Security.Authentication;
using Rystem.CommunicationServices.Business.Mail.Certificates;

namespace Rystem.CommunicationServices.Infrastructures.Certificates;

/// <summary>The server side of every TLS listener: TLS 1.2 or later (006-FR-005), the certificate chosen by SNI.</summary>
public static class TlsServerOptions
{
    public static ServerOptionsSelectionCallback Selection(ICertificateSource source, CertificateUsage usage) =>
        (_, hello, _, _) =>
        {
            var certificate = source.Select(usage, hello.ServerName)
                ?? throw new AuthenticationException("No certificate is loaded.");
            return ValueTask.FromResult(new SslServerAuthenticationOptions
            {
                ServerCertificateContext = certificate.Context,
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                AllowRenegotiation = false,
                ClientCertificateRequired = false
            });
        };
}
