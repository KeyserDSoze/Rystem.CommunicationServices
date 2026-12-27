using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using MailKit;
using MailKit.Net.Smtp;
using MailKit.Security;
using MimeKit;
using Rystem.CommunicationServices.Business.Mail;
using Rystem.CommunicationServices.Business.Mail.Dns;
using Rystem.CommunicationServices.Domains.Mail;
using Rystem.CommunicationServices.Domains.Mail.Dns;
using Rystem.CommunicationServices.Infrastructures.Email;

namespace Rystem.CommunicationServices.MailHost.Delivery;

/// <summary>Connects from a chosen local address.</summary>
public delegate Task<Socket> SocketConnect(IPAddress local, IPEndPoint remote, CancellationToken ct);

public sealed record DirectTimeouts(TimeSpan Connect, TimeSpan Command, TimeSpan FinalReply)
{
    public static DirectTimeouts Default { get; } =
        new(TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(60), TimeSpan.FromMinutes(5));
}

/// <param name="AllowPrivate">Lab only: private, loopback and own addresses may be connected to.</param>
public sealed record DirectNetwork(int Port, bool AllowPrivate, IReadOnlyCollection<IPAddress> OwnAddresses,
    DirectTimeouts Timeouts);

public static class DirectSockets
{
    public static async Task<Socket> ConnectAsync(IPAddress local, IPEndPoint remote, CancellationToken ct)
    {
        var socket = new Socket(remote.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            socket.Bind(new IPEndPoint(local, 0));
            await socket.ConnectAsync(remote, ct);
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}

/// <summary>Delivers one recipient to the mail hosts of its domain (002-FR-021, FR-022, FR-025). Everything up to the
/// fence can be tried with another host; after it there is only one, and a failure once the message data started and
/// without a final reply is uncertain.</summary>
public sealed class DirectDeliveryTransport(IDnsLookup lookup, DirectNetwork network, SmtpAdditionalTrust? trust = null,
    SocketConnect? connect = null) : IDeliveryTransport
{
    private const int MaximumReplyBytes = 64 * 1024;
    private readonly SocketConnect dial = connect ?? DirectSockets.ConnectAsync;

    public async Task<DeliveryResult> DeliverAsync(DeliveryRequest request,
        Func<CancellationToken, Task<HandoffGrant?>> beginHandoff, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(beginHandoff);
        if (request.Direct is not { } route) return Unsent(request, RecipientState.Deferred, "not_configured");
        var bytes = request.Email.CopyMime();
        try
        {
            var format = FormatOptions.Default.Clone();
            format.NewLineFormat = NewLineFormat.Dos;
            format.EnsureNewLine = true;
            using var message = MailKitEmailTransport.Load(bytes, format, request);
            var domains = request.Recipients.Select(x => x[(x.LastIndexOf('@') + 1)..].ToLowerInvariant()).Distinct().ToArray();
            if (message is null || domains.Length != 1)
                return Unsent(request, RecipientState.Failed, "invalid_message");
            return await DeliverAsync(new Outgoing(request, route, message, format, bytes.Length), domains[0], beginHandoff, ct);
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private sealed record Outgoing(DeliveryRequest Request, DirectRoute Route, MimeMessage Message, FormatOptions Format,
        int Size);

    /// <param name="Final">No other host or address is tried.</param>
    /// <param name="Plain">The upgrade to TLS failed: one session in clear text follows.</param>
    private sealed record Session(DeliveryResult Result, bool Final = false, bool Plain = false);

    private sealed class Candidates
    {
        public List<IPAddress> Addresses { get; } = [];
        public bool Unavailable { get; set; }
        public bool OtherFamily { get; set; }
    }

    private async Task<DeliveryResult> DeliverAsync(Outgoing outgoing, string domain,
        Func<CancellationToken, Task<HandoffGrant?>> beginHandoff, CancellationToken ct)
    {
        var request = outgoing.Request;
        var mx = await lookup.LookupAsync(domain, DnsRecordType.Mx, ct);
        var plan = MxPlan.Create(domain, mx.Status switch
        {
            DnsLookupStatus.Ok => MxLookup.Found,
            DnsLookupStatus.NoData => MxLookup.NoData,
            DnsLookupStatus.NxDomain => MxLookup.NoSuchName,
            _ => MxLookup.Unavailable
        }, mx.Answers.Select(x => (x.Preference ?? 0, x.Value)).ToArray(), Random.Shared.Next);
        switch (plan.Status)
        {
            case MxPlanStatus.NullMx: return Unsent(request, RecipientState.Rejected, "null_mx", 556, "5.1.10");
            case MxPlanStatus.NoSuchDomain: return Unsent(request, RecipientState.Rejected, "no_such_domain", 550, "5.1.2");
            case MxPlanStatus.Unavailable: return Unsent(request, RecipientState.Deferred, "dns_failed");
        }

        DeliveryResult? last = null;
        var tried = 0;
        var missing = new Candidates();
        foreach (var host in plan.Hosts)
        {
            var candidates = await ResolveAsync(host, outgoing.Route, ct);
            missing.Unavailable |= candidates.Unavailable;
            missing.OtherFamily |= candidates.OtherFamily;
            foreach (var address in candidates.Addresses)
            {
                if (tried++ == MxPlan.MaximumAddresses || ct.IsCancellationRequested)
                    return last ?? Unsent(request, RecipientState.Deferred, "timeout");
                var session = await SessionAsync(outgoing, host, address, true, beginHandoff, ct);
                if (session.Plain) session = await SessionAsync(outgoing, host, address, false, beginHandoff, ct);
                if (session.Final) return session.Result;
                last = session.Result;
            }
        }
        if (last is not null) return last;
        if (missing.Unavailable) return Unsent(request, RecipientState.Deferred, "dns_failed");
        if (missing.OtherFamily) return Unsent(request, RecipientState.Deferred, "address_family");
        return Unsent(request, RecipientState.Rejected, "no_public_address", 550, "5.4.4");
    }

    // Only addresses that may be connected to, of the family of the sending address.
    private async Task<Candidates> ResolveAsync(string host, DirectRoute route, CancellationToken ct)
    {
        var family = route.LocalAddress.AddressFamily;
        var candidates = new Candidates();
        var (own, other) = family == AddressFamily.InterNetwork
            ? (DnsRecordType.A, DnsRecordType.Aaaa) : (DnsRecordType.Aaaa, DnsRecordType.A);
        var found = await lookup.LookupAsync(host, own, ct);
        candidates.Unavailable = found.Status == DnsLookupStatus.Unavailable;
        candidates.Addresses.AddRange(Allowed(found, route).Where(x => x.AddressFamily == family));
        if (candidates.Addresses.Count > 0 || candidates.Unavailable) return candidates;
        var elsewhere = await lookup.LookupAsync(host, other, ct);
        candidates.Unavailable = elsewhere.Status == DnsLookupStatus.Unavailable;
        candidates.OtherFamily = Allowed(elsewhere, route).Any(x => x.AddressFamily != family);
        return candidates;
    }

    private IEnumerable<IPAddress> Allowed(DnsLookupResult result, DirectRoute route)
    {
        foreach (var answer in result.Status == DnsLookupStatus.Ok ? result.Answers : [])
            if (IPAddress.TryParse(answer.Value, out var address) && (network.AllowPrivate ||
                PublicAddressPolicy.IsPublic(address) && !network.OwnAddresses.Contains(address) &&
                !address.Equals(route.LocalAddress) && !address.Equals(route.PublicAddress)))
                yield return address;
    }

    private async Task<Session> SessionAsync(Outgoing outgoing, string host, IPAddress address, bool upgrade,
        Func<CancellationToken, Task<HandoffGrant?>> beginHandoff, CancellationToken ct)
    {
        var request = outgoing.Request;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var log = new SessionLog(deadline, network.Timeouts);
        var verified = false;
        using var client = new MailKitEmailTransport.SessionClient(log)
        {
            LocalDomain = outgoing.Route.EhloName,
            SslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
            // The certificate is only recorded, and its issuer must not choose addresses this host fetches.
            CheckCertificateRevocation = false,
            DeliveryStatusNotificationType = DeliveryStatusNotificationType.Unspecified
        };
        client.ServerCertificateValidationCallback = (_, certificate, _, errors) =>
        {
            verified = SmtpAdditionalTrust.Proves(certificate, errors, trust);
            return true;
        };
        Socket? socket = null;
        try
        {
            try
            {
                deadline.CancelAfter(network.Timeouts.Connect);
                socket = await dial(outgoing.Route.LocalAddress, new IPEndPoint(address, network.Port), deadline.Token);
                deadline.CancelAfter(network.Timeouts.Command);
                await client.ConnectAsync(socket, host, network.Port,
                    upgrade ? SecureSocketOptions.StartTlsWhenAvailable : SecureSocketOptions.None, deadline.Token);
                if (log.Aborted) throw new SessionAbortedException();
            }
            catch (Exception ex)
            {
                var plain = upgrade && log.UpgradeAsked && !log.Aborted && !ct.IsCancellationRequested;
                var reply = ex as SmtpCommandException;
                var code = reply is null ? (int?)null : (int)reply.StatusCode;
                var enhanced = SmtpReplyClassifier.EnhancedStatus(reply?.Message);
                var reason = log.TooLarge ? "reply_too_large"
                    : log.Injected || log.UpgradeAsked || ex is SslHandshakeException ? "tls_failed"
                    : reply is not null ? "relay_reply"
                    : ex is OperationCanceledException or TimeoutException ? "timeout" : "connect_failed";
                return new(Unsent(request, RecipientState.Deferred, reason, code, enhanced) with
                {
                    Throttled = Throttles(code, enhanced)
                }, Plain: plain);
            }

            var tls = !client.IsSecure ? TlsLevel.None : verified ? TlsLevel.Verified : TlsLevel.Unverified;
            // No other host of the domain is expected to take more.
            if (client.MaxSize > 0 && outgoing.Size > client.MaxSize)
            {
                await QuitAsync(client, deadline.Token);
                return new(Unsent(request, RecipientState.Rejected, "message_too_large", 552, "5.3.4") with { Tls = tls }, true);
            }

            if (!MailKitEmailTransport.CanCarry(client, outgoing.Message))
            {
                await QuitAsync(client, deadline.Token);
                return new(Unsent(request, RecipientState.Rejected, "encoding_unsupported", 554, "5.6.3") with { Tls = tls }, true);
            }

            // The durable fence; its failure belongs to the caller.
            var grant = await beginHandoff(ct);
            if (grant is null) return new(new(false, [], "not_started"), true);
            log.Transmitting();
            var result = await TransmitAsync(client, log, outgoing, grant, deadline.Token);
            // A final reply is already recorded; a failing QUIT cannot undo it.
            await QuitAsync(client, deadline.Token);
            return new(result with { Tls = tls }, true);
        }
        finally { socket?.Dispose(); }
    }

    private static async Task QuitAsync(SmtpClient client, CancellationToken ct)
    {
        try { if (client.IsConnected) await client.DisconnectAsync(true, ct); }
        catch (Exception) { }
    }

    private static async Task<DeliveryResult> TransmitAsync(MailKitEmailTransport.SessionClient client, SessionLog log,
        Outgoing outgoing, HandoffGrant grant, CancellationToken ct)
    {
        var addresses = grant.Recipients;
        var mailboxes = addresses.Select(address => new MailboxAddress(string.Empty, address)).ToArray();
        DeliveryResult Result(RecipientState state, int? code, string? enhanced, string? reason)
        {
            var outcomes = mailboxes.Select((mailbox, i) => client.Refused.TryGetValue(mailbox, out var refused)
                ? new RecipientOutcome(addresses[i], refused.State, refused.Code, refused.Enhanced)
                : new RecipientOutcome(addresses[i], state, code, enhanced)).ToArray();
            return new(true, outcomes, reason, Throttled: outcomes.Any(x => Throttles(x.Code, x.EnhancedStatus)));
        }

        var email = outgoing.Request.Email.Envelope;
        // The token is private and never the message identifier.
        if (grant.FeedbackToken == Guid.Empty || grant.FeedbackToken == email.MessageId)
            return Result(RecipientState.Deferred, null, null, "invalid_correlation");
        if (client.Capabilities.HasFlag(SmtpCapabilities.Dsn))
        {
            client.EnvelopeId = grant.FeedbackToken;
            client.DeliveryStatusNotificationType = DeliveryStatusNotificationType.HeadersOnly;
        }
        var returnPath = ReturnPathAddress.Format(grant.FeedbackToken, outgoing.Route.ReturnPathLabel,
            email.From[(email.From.LastIndexOf('@') + 1)..]);
        try
        {
            var response = await client.SendAsync(outgoing.Format, outgoing.Message,
                new MailboxAddress(string.Empty, returnPath), mailboxes, ct);
            return Result(RecipientState.Accepted, 250, SmtpReplyClassifier.EnhancedStatus(response),
                client.Refused.Count > 0 ? "relay_reply" : null);
        }
        catch (MailKitEmailTransport.NoRecipientAcceptedException)
        {
            return Result(RecipientState.Deferred, null, null, "relay_reply");
        }
        catch (SmtpCommandException ex) when (SmtpReplyClassifier.Classify((int)ex.StatusCode)
            is { } state && state != RecipientState.Accepted)
        {
            // A refused sender says nothing about a recipient's mailbox.
            var enhanced = SmtpReplyClassifier.EnhancedStatus(ex.Message);
            if (ex.ErrorCode == SmtpErrorCode.SenderNotAccepted && SmtpReplyClassifier.AboutMailbox(enhanced)) enhanced = null;
            return Result(state, (int)ex.StatusCode, enhanced, "relay_reply");
        }
        catch (Exception)
        {
            // No exception details, addresses or raw SMTP replies leave this method.
            return Result(log.Started ? RecipientState.Uncertain : RecipientState.Deferred, null, null,
                log.TooLarge ? "reply_too_large" : ct.IsCancellationRequested ? "timeout" : "connection_lost");
        }
    }

    private static bool Throttles(int? code, string? enhanced) =>
        code == 421 || code is >= 400 and < 500 && enhanced?.StartsWith("4.7.", StringComparison.Ordinal) == true;

    private static DeliveryResult Unsent(DeliveryRequest request, RecipientState state, string reason, int? code = null,
        string? enhanced = null) =>
        new(false, request.Recipients.Select(x => new RecipientOutcome(x, state, code, enhanced)).ToArray(), reason);

    private sealed class SessionAbortedException : Exception;

    // Nothing is stored or written anywhere. It bounds what a peer may send, notices the start of the message data and
    // restarts the time allowed for each reply.
    private sealed class SessionLog(CancellationTokenSource deadline, DirectTimeouts timeouts) : IProtocolLogger
    {
        private readonly MailKitEmailTransport.DataBoundary boundary = new();
        private readonly List<byte> upgradeReply = [];
        private bool upgrading, transmitting;
        private int received;

        public bool Started => boundary.Started;
        public bool UpgradeAsked { get; private set; }
        public bool Injected { get; private set; }
        public bool TooLarge { get; private set; }
        public bool Aborted => Injected || TooLarge;
        public IAuthenticationSecretDetector? AuthenticationSecretDetector { get; set; }

        public void Transmitting()
        {
            transmitting = true;
            Arm();
        }

        public void LogConnect(Uri uri) { }

        public void LogClient(byte[] buffer, int offset, int count)
        {
            upgrading = !transmitting && buffer.AsSpan(offset, count).StartsWith("STARTTLS"u8);
            UpgradeAsked |= upgrading;
            boundary.LogClient(buffer, offset, count);
            Arm();
        }

        public void LogServer(byte[] buffer, int offset, int count)
        {
            if ((received += count) > MaximumReplyBytes)
            {
                TooLarge = true;
                throw new SessionAbortedException();
            }
            // Anything after the reply to STARTTLS arrived unprotected and would be read as protected.
            if (upgrading)
            {
                upgradeReply.AddRange(buffer.AsSpan(offset, count));
                if (FollowsFinalLine(upgradeReply))
                {
                    Injected = true;
                    throw new SessionAbortedException();
                }
            }
            boundary.LogServer(buffer, offset, count);
            Arm();
        }

        private static bool FollowsFinalLine(List<byte> reply)
        {
            var start = 0;
            for (var i = 0; i < reply.Count; i++)
            {
                if (reply[i] != '\n') continue;
                if (i - start < 4 || reply[start + 3] != '-') return i + 1 < reply.Count;
                start = i + 1;
            }
            return false;
        }

        private void Arm()
        {
            if (transmitting) deadline.CancelAfter(Started ? timeouts.FinalReply : timeouts.Command);
        }

        public void Dispose() => boundary.Dispose();
    }
}
