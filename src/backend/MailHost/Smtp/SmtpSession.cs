using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using Rystem.CommunicationServices.Business.Mail.Certificates;
using Rystem.CommunicationServices.Business.Mail.Inbound;
using Rystem.CommunicationServices.Domains.Mail.Authentication;
using Rystem.CommunicationServices.Domains.Mail.Smtp;
using Rystem.CommunicationServices.Infrastructures.Certificates;

namespace Rystem.CommunicationServices.MailHost.Smtp;

/// <summary>Counters only: how sessions end and which replies are given (004-FR-034). No address, name or text.</summary>
internal static class SmtpMetrics
{
    private static readonly Meter Meter = new("Rystem.CommunicationServices.MailHost");
    public static readonly Counter<long> Sessions = Meter.CreateCounter<long>("rystem.smtp.sessions");
    public static readonly Counter<long> Messages = Meter.CreateCounter<long>("rystem.smtp.messages");
    public static readonly Counter<long> Authentications = Meter.CreateCounter<long>("rystem.smtp.authentications");
    public static readonly Counter<long> SendingRefusals = Meter.CreateCounter<long>("rystem.smtp.sending_refusals");
}

/// <summary>The SMTP server side of one connection (004). Only CR LF ends a line, every read has a deadline, nothing
/// sent too early is ever interpreted, and success is answered only after the handler has finished. With sign-in it
/// is a submission server: the handler is the signed-in user's, and before it no mail is taken.</summary>
public sealed class SmtpSession(SmtpProfile profile, IInboundMailHandler? handler, ICertificateSource certificates,
    TimeProvider time, ILogger logger, ISmtpAuthentication? authentication = null)
{
    public Task RunAsync(Socket socket, IPAddress client, CancellationToken draining, CancellationToken abort) =>
        new Conversation(this, socket, client, draining, abort).RunAsync();

    /// <summary>Why a conversation ended: a reply still to be said, and a word for the log.</summary>
    private sealed class Ending(string reason, SmtpReply? reply = null) : Exception
    {
        public string Reason { get; } = reason;
        public SmtpReply? Reply { get; } = reply;
    }

    private sealed class Conversation(SmtpSession owner, Socket socket, IPAddress client, CancellationToken draining,
        CancellationToken abort)
    {
        private readonly SmtpProfile profile = owner.Profile;
        private readonly string id = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));
        private readonly byte[] input = new byte[8192];
        private int start, end;
        private Stream stream = null!;
        private CancellationTokenSource lifetime = null!;
        private bool secured;
        private string? hello;
        private IInboundTransaction? transaction;
        private int recipients, transactions, errors, unknown, idle, signInFailures;
        private IInboundMailHandler? handler = owner.Handler;
        private IDisposable? signedIn;
        private Func<IDisposable?>? room;
        private long connected;
        // Cancelled once the signed-in user may not go on: whatever is being waited for from the client is given up.
        private readonly CancellationTokenSource withdrawn = new();
        private SmtpReply? withdrawal;
        private Task watching = Task.CompletedTask;
        private bool Submission => owner.Authentication is not null;

        public async Task RunAsync()
        {
            using var expiry = new CancellationTokenSource(profile.SessionLifetime, owner.Time);
            lifetime = CancellationTokenSource.CreateLinkedTokenSource(abort, expiry.Token);
            stream = new NetworkStream(socket, ownsSocket: false);
            var reason = "closed";
            connected = owner.Time.GetTimestamp();
            try
            {
                if (profile.ImplicitTls) await SecureAsync();
                await GreetAsync();
                while (await CommandAsync()) { }
                reason = "quit";
            }
            catch (Ending ending)
            {
                reason = ending.Reason;
                if (ending.Reply is { } reply) await LastWordAsync(reply);
            }
            catch (OperationCanceledException) when (expiry.IsCancellationRequested && !abort.IsCancellationRequested)
            {
                reason = "lifetime";
                await LastWordAsync(new(421, "4.4.2", "Session time is over"));
            }
            catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or AuthenticationException)
            {
                reason = ex is AuthenticationException ? "tls_failed" : "connection_lost";
            }
            finally
            {
                await lifetime.CancelAsync();
                await watching;
                signedIn?.Dispose();
                withdrawn.Dispose();
                lifetime.Dispose();
                await stream.DisposeAsync();
                SmtpMetrics.Sessions.Add(1, new KeyValuePair<string, object?>("ended", reason));
                owner.Logger.LogDebug("SMTP session {Session} ended: {Reason}.", id, reason);
            }
        }

        private async Task GreetAsync()
        {
            if (profile.GreetingDelay > TimeSpan.Zero) await Task.Delay(profile.GreetingDelay, owner.Time, lifetime.Token);
            if (Early()) throw new Ending("early_talker", new(554, "5.5.1", "Wait for the greeting"));
            if (draining.IsCancellationRequested) throw new Ending("draining", Unavailable);
            await SendAsync(new(220, null, profile.HostName + " ESMTP"));
        }

        private static SmtpReply Unavailable => new(421, "4.3.2", "Service is shutting down");
        private static SmtpReply TimedOut => new(421, "4.4.2", "Timeout");
        private static SmtpReply Failure => new(451, "4.3.0", "Temporary failure, try again later");
        private static SmtpReply OutOfOrder => new(503, "5.5.1", "Bad sequence of commands");

        // Anything the client sent that has not been asked for yet.
        private bool Early() => end > start || !secured && socket.Available > 0;

        private async Task<bool> CommandAsync()
        {
            // A token makes a sign-in line long.
            var line = await LineAsync(Submission && secured && signedIn is null);
            var parsed = SmtpCommandParser.Parse(line, Submission);
            // It may carry a password.
            if (Submission) line.AsSpan().Clear();
            if (parsed.Error is { } error)
            {
                await ProtocolErrorAsync(error);
                return true;
            }
            var command = parsed.Command!;
            // Commands that move nothing forward would otherwise hold a connection for its whole lifetime.
            if (command.Verb is SmtpVerb.Helo or SmtpVerb.Ehlo or SmtpVerb.Noop or SmtpVerb.Rset or SmtpVerb.Vrfy
                    or SmtpVerb.Help && ++idle > profile.MaximumIdleCommands)
                throw new Ending("idle_commands", new(421, "4.7.0", "Too many commands without a message"));
            if (Submission && signedIn is null && command.Verb is SmtpVerb.Mail or SmtpVerb.Rcpt or SmtpVerb.Data)
            {
                await ProtocolErrorAsync(secured
                    ? new(530, "5.7.0", "Authentication required")
                    : new(530, "5.7.0", "Must issue a STARTTLS command first"));
                return true;
            }
            switch (command.Verb)
            {
                case SmtpVerb.Helo:
                    Forget();
                    hello = command.Argument;
                    await SendAsync(new(250, null, profile.HostName));
                    break;
                case SmtpVerb.Ehlo:
                    Forget();
                    hello = command.Argument;
                    await SendAsync(Extensions());
                    break;
                case SmtpVerb.Mail:
                    await MailAsync(command);
                    break;
                case SmtpVerb.Rcpt:
                    await RecipientAsync(command);
                    break;
                case SmtpVerb.Data:
                    await DataAsync();
                    break;
                case SmtpVerb.Rset:
                    Forget();
                    await SendAsync(new(250, "2.0.0", "Ok"));
                    break;
                case SmtpVerb.Noop:
                    await SendAsync(new(250, "2.0.0", "Ok"));
                    break;
                case SmtpVerb.Vrfy:
                    await SendAsync(new(252, "2.5.2", "Cannot verify"));
                    break;
                case SmtpVerb.Help:
                    await SendAsync(new(214, "2.0.0", "See RFC 5321"));
                    break;
                case SmtpVerb.Quit:
                    await SendAsync(new(221, "2.0.0", "Bye"));
                    return false;
                case SmtpVerb.StartTls:
                    await StartTlsAsync();
                    break;
                case SmtpVerb.Auth when Submission:
                    await AuthenticateAsync(command.Argument);
                    break;
                case SmtpVerb.Bdat:
                    // The chunk behind it must never be read as commands.
                    throw new Ending("chunking", new(502, "5.5.1", "Command not implemented"));
                default:
                    await SendAsync(new(502, "5.5.1", "Command not implemented"));
                    break;
            }
            return true;
        }

        private SmtpReply Extensions()
        {
            var lines = new List<string>
            {
                profile.HostName, "SIZE " + profile.MaximumMessageBytes, "PIPELINING", "8BITMIME", "ENHANCEDSTATUSCODES"
            };
            if (!secured && owner.Certificates.Select(profile.Certificate, null) is not null) lines.Add("STARTTLS");
            // Never offered where the password would cross the network in the clear.
            if (Submission && secured && signedIn is null) lines.Add("AUTH PLAIN LOGIN OAUTHBEARER XOAUTH2");
            return new(250, null, lines.ToArray());
        }

        private void Forget()
        {
            transaction = null;
            recipients = 0;
        }

        private async Task MailAsync(SmtpCommand command)
        {
            if (hello is null || transaction is not null)
            {
                await ProtocolErrorAsync(OutOfOrder);
                return;
            }
            if (transactions >= profile.MaximumTransactions)
                throw new Ending("too_many_transactions", new(421, "4.7.0", "Too many messages in one session"));
            if (command.Size > profile.MaximumMessageBytes)
            {
                await SendAsync(TooLarge);
                return;
            }
            transactions++;
            var envelope = new InboundEnvelope(id, client, hello, secured, command.Path!.Address, command.Size);
            var started = await TryAsync(() => handler!.BeginAsync(envelope, lifetime.Token),
                new InboundStart(Failure, null));
            if (started.Reply.IsSuccess) transaction = started.Transaction;
            await AnswerAsync(started.Reply);
        }

        private static SmtpReply TooLarge => new(552, "5.3.4", "Message too large");

        private async Task RecipientAsync(SmtpCommand command)
        {
            if (transaction is null)
            {
                await ProtocolErrorAsync(OutOfOrder);
                return;
            }
            if (recipients >= profile.MaximumRecipients)
            {
                await SendAsync(new(452, "4.5.3", "Too many recipients, send the others separately"));
                return;
            }
            var current = transaction;
            var reply = await TryAsync(() => current.AddRecipientAsync(command.Path!.Address, lifetime.Token), Failure);
            if (reply.IsSuccess) recipients++;
            else if (reply.Code >= 500)
            {
                // A client that guesses addresses is slowed down and then sent away.
                if (++unknown >= profile.MaximumUnknownRecipients)
                    throw new Ending("unknown_recipients", new(421, "4.7.0", "Too many unknown recipients"));
                if (unknown > profile.UnknownRecipientsBeforeDelay)
                    await Task.Delay(profile.UnknownRecipientDelay, owner.Time, lifetime.Token);
            }
            await AnswerAsync(reply);
        }

        private async Task DataAsync()
        {
            if (transaction is null)
            {
                await ProtocolErrorAsync(OutOfOrder);
                return;
            }
            if (recipients == 0)
            {
                await ProtocolErrorAsync(new(554, "5.5.1", "No valid recipients"));
                return;
            }
            if (Early()) throw new Ending("early_data", new(554, "5.5.1", "Wait before sending the data"));
            var current = transaction;
            Forget();
            var promised = room?.Invoke();
            if (room is not null && promised is null)
            {
                await SendAsync(new(451, "4.3.1", "Too many messages at once, try again later"));
                return;
            }
            SmtpReply reply;
            // The room is free again before the sender is told how its message went.
            using (promised)
            {
                await SendAsync(new(354, null, "End data with <CR><LF>.<CR><LF>"));
                using var message = new MessageBuffer(profile.MemoryBufferBytes, profile.BufferDirectory);
                reply = await ReadDataAsync(message) ?? await TryAsync(async () =>
                {
                    await using var content = message.OpenRead();
                    return await current.AcceptAsync(content, lifetime.Token);
                }, Failure);
            }
            idle = 0;
            SmtpMetrics.Messages.Add(1, new KeyValuePair<string, object?>("reply", reply.Code / 100 + "xx"));
            owner.Logger.LogInformation("SMTP session {Session}: message answered {Code}.", id, reply.Code);
            await AnswerAsync(reply);
        }

        /// <returns>Null when the message is complete and within its limits, otherwise the refusal.</returns>
        private async Task<SmtpReply?> ReadDataAsync(MessageBuffer message)
        {
            var decoder = new SmtpDataDecoder(profile.MaximumMessageBytes);
            // Beyond this the sender is not listening to the size limit; the rest is not read.
            var abandon = profile.MaximumMessageBytes + 65536;
            using var expiry = new CancellationTokenSource(profile.DataDeadline, owner.Time);
            using var whole = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, expiry.Token, withdrawn.Token);
            while (true)
            {
                if (withdrawn.IsCancellationRequested) throw Withdrawn;
                if (expiry.IsCancellationRequested) throw new Ending("timeout", TimedOut);
                if (start == end && !await FillAsync(profile.DataTimeout, whole.Token))
                    throw new Ending("closed_in_data");
                var status = decoder.Decode(input.AsSpan(start, end - start), message, out var consumed);
                start += consumed;
                if (status == SmtpDataStatus.Violation)
                    throw new Ending("smuggling", new(554, "5.6.0", "Bare line breaks and NUL are not accepted"));
                if (status == SmtpDataStatus.Complete) break;
                if (decoder.Length > abandon) throw new Ending("oversized", TooLarge);
            }
            // Answered only once the data ended: closing while the sender still writes could lose the answer.
            if (message.Failed) owner.Logger.LogWarning("SMTP session {Session}: the message could not be buffered.", id);
            return decoder.Problem switch
            {
                SmtpDataProblem.None => message.Failed ? Failure : null,
                SmtpDataProblem.LineTooLong => new(500, "5.5.2", "Line too long"),
                SmtpDataProblem.HeaderTooLarge or SmtpDataProblem.TooManyHeaders => new(552, "5.3.4", "Message header too large"),
                _ => TooLarge
            };
        }

        /// <summary>What a signed-in user's handler answers. 421 closes the connection (RFC 5321).</summary>
        private Task AnswerAsync(SmtpReply reply) =>
            Submission && reply.Code == 421 ? throw new Ending("refused", reply) : SendAsync(reply);

        private const int MaximumSasl = 1024, MaximumBearerSasl = 6144;

        private async Task AuthenticateAsync(string argument)
        {
            if (!secured)
            {
                await ProtocolErrorAsync(new(538, "5.7.11", "Encryption required"));
                return;
            }
            if (hello is null || signedIn is not null || transaction is not null)
            {
                await ProtocolErrorAsync(OutOfOrder);
                return;
            }
            var parts = argument.Split(' ');
            if (argument.Length == 0 || parts.Length > 2)
            {
                await ProtocolErrorAsync(new(501, "5.5.4", "Syntax error in parameters"));
                return;
            }
            var initial = parts.Length == 2 ? parts[1] : null;
            SaslCredentials? credentials;
            var mechanism = parts[0].ToUpperInvariant();
            var token = mechanism is "OAUTHBEARER" or "XOAUTH2";
            switch (mechanism)
            {
                case "OAUTHBEARER" or "XOAUTH2":
                {
                    if (await ResponseAsync(initial, "", MaximumBearerSasl) is not { } message) return;
                    credentials = mechanism == "XOAUTH2" ? SaslBearer.ParseXOAuth2(message) : SaslBearer.ParseOAuthBearer(message);
                    CryptographicOperations.ZeroMemory(message);
                    break;
                }
                case "PLAIN":
                {
                    if (await ResponseAsync(initial, "") is not { } message) return;
                    credentials = SaslPlain.Parse(message);
                    CryptographicOperations.ZeroMemory(message);
                    break;
                }
                case "LOGIN":
                {
                    // "Username:" and "Password:".
                    if (await ResponseAsync(initial, "VXNlcm5hbWU6") is not { } user) return;
                    if (await ResponseAsync(null, "UGFzc3dvcmQ6") is not { } secret) return;
                    // The same rules as PLAIN for what a name and a password may hold.
                    byte[] message = [0, .. user, 0, .. secret];
                    credentials = SaslPlain.Parse(message);
                    CryptographicOperations.ZeroMemory(message);
                    CryptographicOperations.ZeroMemory(secret);
                    break;
                }
                default:
                    await ProtocolErrorAsync(new(504, "5.5.4", "Unrecognized authentication type"));
                    return;
            }
            var signIn = credentials is null ? new(SmtpSignInResult.Failed) : await SignInAsync(credentials, token);
            SmtpMetrics.Authentications.Add(1,
                new KeyValuePair<string, object?>("result", signIn.Result.ToString().ToLowerInvariant()));
            switch (signIn.Result)
            {
                case SmtpSignInResult.Success:
                    (handler, signedIn, room) = (signIn.Handler, signIn.Lease, signIn.Room);
                    if (signIn.Current is { } current) watching = WatchAsync(current, signIn.Expires);
                    await SendAsync(new(235, "2.7.0", "Authentication successful"));
                    break;
                case SmtpSignInResult.Failed or SmtpSignInResult.Throttled:
                    // RFC 7628: the error comes first, and the client answers it before the reply.
                    if (token && credentials is not null && signIn.Result == SmtpSignInResult.Failed)
                    {
                        await SendAsync(new(334, null, SaslBearer.InvalidToken));
                        (await LineAsync()).AsSpan().Clear();
                    }
                    // Guessing is slowed down and then sent away; every node also counts (009-FR-008).
                    signInFailures++;
                    await Task.Delay(profile.SignInFailureDelay * signInFailures, owner.Time, lifetime.Token);
                    await SendAsync(signIn.Result == SmtpSignInResult.Failed
                        ? new(535, "5.7.8", "Authentication failed")
                        : new(454, "4.7.0", "Too many attempts, try again later"));
                    if (signInFailures >= profile.MaximumSignInFailures)
                        throw new Ending("authentication_failures", new(421, "4.7.0", "Too many failures"));
                    break;
                case SmtpSignInResult.TooManyConnections:
                    throw new Ending("principal_connections", new(421, "4.7.0", "Too many connections"));
                default:
                    await SendAsync(new(454, "4.7.0", "Temporary authentication failure"));
                    break;
            }
        }

        private async Task<SmtpSignIn> SignInAsync(SaslCredentials credentials, bool token)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            deadline.CancelAfter(TimeSpan.FromSeconds(15));
            try
            {
                return token
                    ? await owner.Authentication!.SignInWithTokenAsync(credentials.User, credentials.Secret, client, deadline.Token)
                    : await owner.Authentication!.SignInAsync(credentials.User, credentials.Secret, client, deadline.Token);
            }
            catch (Exception ex) when (!lifetime.IsCancellationRequested)
            {
                owner.Logger.LogWarning("SMTP session {Session}: authentication is unavailable: {Error}.", id, ex.GetType().Name);
                return new(SmtpSignInResult.Unavailable);
            }
        }

        /// <summary>Looks again from time to time at what allowed the sign-in, however little the client says
        /// (009-AC-04). A check that cannot be made is repeated, and after too long the session ends.</summary>
        private async Task WatchAsync(Func<CancellationToken, Task<bool>> current, DateTimeOffset? expires)
        {
            var retry = profile.Revalidate < TimeSpan.FromSeconds(5) ? profile.Revalidate : TimeSpan.FromSeconds(5);
            var (checkedAt, pause) = (owner.Time.GetTimestamp(), profile.Revalidate);
            while (!lifetime.IsCancellationRequested)
            {
                try
                {
                    // A token is looked at again when it ends, however far away the next check is.
                    if (expires - owner.Time.GetUtcNow() is { } left && left < pause)
                        pause = left > TimeSpan.Zero ? left + TimeSpan.FromMilliseconds(1) : TimeSpan.Zero;
                    await Task.Delay(pause, owner.Time, lifetime.Token);
                    var asked = owner.Time.GetTimestamp();
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                    deadline.CancelAfter(TimeSpan.FromSeconds(5));
                    if (!await current(deadline.Token))
                    {
                        await WithdrawAsync(new(421, "4.7.0", "This session may not send any more"));
                        return;
                    }
                    (checkedAt, pause) = (asked, profile.Revalidate);
                }
                catch (Exception ex) when (!lifetime.IsCancellationRequested)
                {
                    owner.Logger.LogWarning("SMTP session {Session} could not be checked: {Error}.", id, ex.GetType().Name);
                    if (owner.Time.GetElapsedTime(checkedAt) >= profile.UncheckedGrace)
                    {
                        await WithdrawAsync(Failure with { Code = 421 });
                        return;
                    }
                    pause = retry;
                }
                catch (OperationCanceledException) { return; }
            }
        }

        private Task WithdrawAsync(SmtpReply reply)
        {
            withdrawal = reply;
            return withdrawn.CancelAsync();
        }

        private Ending Withdrawn => new("withdrawn", withdrawal);

        /// <summary>One SASL response: the initial one, or the line answering the challenge.</summary>
        /// <returns>Null when the exchange was already refused.</returns>
        private async Task<byte[]?> ResponseAsync(string? initial, string challenge, int maximum = MaximumSasl)
        {
            var text = initial;
            if (text is null)
            {
                await SendAsync(new(334, null, challenge));
                var line = await LineAsync(token: maximum > MaximumSasl);
                text = Encoding.Latin1.GetString(line);
                line.AsSpan().Clear();
            }
            if (text == "*")
            {
                await ProtocolErrorAsync(new(501, "5.7.0", "Authentication cancelled"));
                return null;
            }
            var response = SaslText.Decode(text, maximum);
            if (response is null) await ProtocolErrorAsync(new(501, "5.5.2", "Cannot decode the response"));
            return response;
        }

        private async Task StartTlsAsync()
        {
            if (secured)
            {
                await ProtocolErrorAsync(OutOfOrder);
                return;
            }
            if (owner.Certificates.Select(profile.Certificate, null) is null)
            {
                await SendAsync(new(502, "5.5.1", "Command not implemented"));
                return;
            }
            // Plaintext after the command would be read as if it came encrypted: it ends the connection.
            if (Early()) throw new Ending("starttls_injection");
            await SendAsync(new(220, "2.0.0", "Ready to start TLS"));
            await SecureAsync();
            hello = null;
            Forget();
            start = end = 0;
        }

        private async Task SecureAsync()
        {
            if (owner.Certificates.Select(profile.Certificate, null) is null) throw new Ending("no_certificate");
            // Owned by the conversation before the handshake, so that a failed one is disposed with it.
            var tls = new SslStream(stream, leaveInnerStreamOpen: false);
            stream = tls;
            using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token))
            {
                deadline.CancelAfter(HandshakeTimeout);
                await tls.AuthenticateAsServerAsync(TlsServerOptions.Selection(owner.Certificates, profile.Certificate), null,
                    deadline.Token);
            }
            secured = true;
        }

        private TimeSpan HandshakeTimeout =>
            profile.CommandTimeout < TimeSpan.FromSeconds(60) ? profile.CommandTimeout : TimeSpan.FromSeconds(60);

        private async Task ProtocolErrorAsync(SmtpReply reply)
        {
            await SendAsync(reply);
            if (++errors >= profile.MaximumErrors)
                throw new Ending("too_many_errors", new(421, "4.7.0", "Too many errors"));
        }

        // The handler's failures are ours, never the sender's: they are answered as temporary.
        private async Task<T> TryAsync<T>(Func<Task<T>> action, T failure)
        {
            try { return await action(); }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                owner.Logger.LogWarning("SMTP session {Session} could not be served: {Error}.", id, ex.GetType().Name);
                return failure;
            }
        }

        /// <summary>One command line. The whole line has one deadline, however slowly it arrives.</summary>
        private async Task<byte[]> LineAsync(bool signingIn = false, bool token = false)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, withdrawn.Token);
            deadline.CancelAfter(Patience());
            while (true)
            {
                var buffered = input.AsSpan(start, end - start);
                // A token answering a challenge is a line without a command in front of it.
                var maximum = token || signingIn && SmtpCommandParser.IsSignIn(buffered)
                    ? SmtpCommandParser.MaximumSignInLineOctets : SmtpCommandParser.MaximumLineOctets;
                var status = SmtpCommandParser.FindLine(buffered, out var length, maximum);
                switch (status)
                {
                    case SmtpLineStatus.Complete:
                        if (withdrawn.IsCancellationRequested) throw Withdrawn;
                        if (draining.IsCancellationRequested) throw new Ending("draining", Unavailable);
                        var line = input.AsSpan(start, length).ToArray();
                        // It may carry a password.
                        if (Submission) input.AsSpan(start, length).Clear();
                        start += length + 2;
                        return line;
                    case SmtpLineStatus.TooLong:
                        throw new Ending("line_too_long", new(500, "5.5.6", "Line too long"));
                    case SmtpLineStatus.BareLineBreak or SmtpLineStatus.Nul:
                        throw new Ending("bare_line_break", new(500, "5.5.2", "Bare line breaks and NUL are not accepted"));
                }
                using var waiting = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token, draining);
                try
                {
                    if (!await ReadAsync(waiting.Token)) throw new Ending("closed");
                }
                catch (OperationCanceledException) when (!lifetime.IsCancellationRequested)
                {
                    throw withdrawn.IsCancellationRequested ? Withdrawn
                        : draining.IsCancellationRequested
                        ? new Ending("draining", Unavailable)
                        : new Ending("timeout", TimedOut);
                }
            }
        }

        // Until a user has signed in, the whole time for it is also a limit, however the lines are spread.
        private TimeSpan Patience()
        {
            if (!Submission || signedIn is not null) return profile.CommandTimeout;
            var left = profile.SignInTimeout - owner.Time.GetElapsedTime(connected);
            if (left <= TimeSpan.Zero) throw new Ending("timeout", TimedOut);
            return left < profile.CommandTimeout ? left : profile.CommandTimeout;
        }

        private async Task<bool> FillAsync(TimeSpan timeout, CancellationToken ct)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(timeout);
            try { return await ReadAsync(deadline.Token); }
            catch (OperationCanceledException) when (!lifetime.IsCancellationRequested)
            {
                throw withdrawn.IsCancellationRequested ? Withdrawn : new Ending("timeout", TimedOut);
            }
        }

        private async Task<bool> ReadAsync(CancellationToken ct)
        {
            if (start > 0)
            {
                input.AsSpan(start, end - start).CopyTo(input);
                (start, end) = (0, end - start);
            }
            var count = await stream.ReadAsync(input.AsMemory(end), ct);
            end += count;
            return count > 0;
        }

        private async Task SendAsync(SmtpReply reply)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(abort);
            deadline.CancelAfter(HandshakeTimeout);
            await stream.WriteAsync(reply.ToBytes(), deadline.Token);
            await stream.FlushAsync(deadline.Token);
        }

        /// <summary>A reply before closing. Unread input would turn the close into a reset that loses it, so the
        /// sending side is closed first and a little of the rest is thrown away.</summary>
        private async Task LastWordAsync(SmtpReply reply)
        {
            try
            {
                await SendAsync(reply);
                socket.Shutdown(SocketShutdown.Send);
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(abort);
                deadline.CancelAfter(TimeSpan.FromSeconds(1));
                var rest = new byte[4096];
                for (var read = 0; read < 65536;)
                {
                    var count = await socket.ReceiveAsync(rest, SocketFlags.None, deadline.Token);
                    if (count == 0) break;
                    read += count;
                }
            }
            catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or InvalidOperationException) { }
        }
    }

    private SmtpProfile Profile => profile;
    private IInboundMailHandler? Handler => handler;
    private ISmtpAuthentication? Authentication => authentication;
    private ICertificateSource Certificates => certificates;
    private TimeProvider Time => time;
    private ILogger Logger => logger;
}
