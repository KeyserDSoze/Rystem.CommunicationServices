using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Sockets;
using Rystem.CommunicationServices.Business.Mail.Authentication;
using Rystem.CommunicationServices.Business.Mail.Certificates;
using Rystem.CommunicationServices.Business.Mail.Mailboxes;
using Rystem.CommunicationServices.MailHost.Hosting;

namespace Rystem.CommunicationServices.MailHost.Imap;

/// <summary>Counters only: how sessions and sign-ins end. No address, command or name.</summary>
internal static class ImapMetrics
{
    private static readonly Meter Meter = new("Rystem.CommunicationServices.MailHost");
    public static readonly Counter<long> Sessions = Meter.CreateCounter<long>("rystem.imap.sessions");
    public static readonly Counter<long> Authentications = Meter.CreateCounter<long>("rystem.imap.authentications");
}

/// <summary>What the sessions of one process share.</summary>
public sealed class ImapServer(ImapOptions options, IMailAuthenticator authenticator, IMailboxStore store,
    IMailboxNotifications notifications, ICertificateSource certificates, TimeProvider time, ILogger logger)
{
    private readonly PrincipalConnections principals = new(options.MaximumConnectionsPerPrincipal);

    internal UploadBudget Uploads { get; } = new(options.MaximumUploadBytes, options.MaximumUploadBytesPerPrincipal);
    internal ImapOptions Options => options;
    internal IMailAuthenticator Authenticator => authenticator;
    internal IMailboxStore Store => store;
    internal IMailboxNotifications Notifications => notifications;
    internal ICertificateSource Certificates => certificates;
    internal TimeProvider Time => time;
    internal ILogger Logger => logger;

    public Task RunAsync(Socket socket, IPAddress client, CancellationToken draining, CancellationToken abort) =>
        new ImapSession(this, socket, client, draining, abort).RunAsync();

    /// <returns>One of the principal's sessions on this node, or null when it holds as many as it may.</returns>
    internal IDisposable? EnterPrincipal(Guid principal) => principals.Enter(principal);
}
