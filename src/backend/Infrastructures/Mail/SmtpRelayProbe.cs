using System.Security.Authentication;
using MailKit.Net.Smtp;
using MailKit.Security;
using Rystem.CommunicationServices.Business.Mail;
using Rystem.CommunicationServices.Domains.Mail;
using Rystem.CommunicationServices.Infrastructures.Email;
using AuthenticationException = MailKit.Security.AuthenticationException;

namespace Rystem.CommunicationServices.Infrastructures.Mail;

/// <summary>Connects, secures and authenticates like a delivery, then quits before any envelope (002-FR-007).</summary>
public sealed class SmtpRelayProbe(SafeSocketConnector connector, SmtpAdditionalTrust? trust = null) : IRelayProbe
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);

    public async Task<RelayTestResult> TestAsync(StoredRelay relay, string password, bool allowPrivate, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(Timeout);
        var authenticating = false;
        try
        {
            using var socket = await connector.ConnectAsync(relay.Host, relay.Port, allowPrivate, deadline.Token);
            using var client = new SmtpClient
            {
                Timeout = (int)Timeout.TotalMilliseconds,
                SslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                CheckCertificateRevocation = true
            };
            SmtpAdditionalTrust.Apply(client, trust);
            await client.ConnectAsync(socket, relay.Host, relay.Port,
                relay.Tls == RelayTlsMode.StartTls ? SecureSocketOptions.StartTls : SecureSocketOptions.SslOnConnect,
                deadline.Token);
            if (!client.IsSecure) return RelayTestResult.TlsFailed;
            authenticating = true;
            await client.AuthenticateAsync(relay.Username, password, deadline.Token);
            try { await client.DisconnectAsync(true, deadline.Token); }
            catch (Exception) { }
            return RelayTestResult.Ok;
        }
        // Fixed results only: no reply text, address or exception leaves this method.
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return RelayTestResult.Timeout; }
        catch (OperationCanceledException) { throw; }
        catch (TimeoutException) { return RelayTestResult.Timeout; }
        catch (DestinationException ex)
        {
            return ex.Failure switch
            {
                DestinationFailure.Dns => RelayTestResult.DnsFailed,
                DestinationFailure.Address => RelayTestResult.AddressNotAllowed,
                _ => RelayTestResult.ConnectFailed
            };
        }
        catch (SslHandshakeException) { return RelayTestResult.TlsFailed; }
        catch (AuthenticationException) { return RelayTestResult.AuthenticationFailed; }
        // STARTTLS or AUTH is not offered.
        catch (NotSupportedException) { return authenticating ? RelayTestResult.AuthenticationFailed : RelayTestResult.TlsFailed; }
        catch (SmtpCommandException) { return authenticating ? RelayTestResult.AuthenticationFailed : RelayTestResult.ConnectFailed; }
        catch (Exception) { return RelayTestResult.ConnectFailed; }
    }
}
