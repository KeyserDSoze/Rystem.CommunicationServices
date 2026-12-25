using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using Rystem.CommunicationServices.Business.Mail.Certificates;
using Rystem.CommunicationServices.Business.Mail.Inbound;
using Rystem.CommunicationServices.Domains.Mail.Smtp;
using Rystem.CommunicationServices.Infrastructures.Certificates;

namespace Rystem.CommunicationServices.MailHost.Smtp;

/// <summary>Counters only: how sessions end and which replies are given (004-FR-034). No address, name or text.</summary>
internal static class SmtpMetrics
{
    private static readonly Meter Meter = new("Rystem.CommunicationServices.MailHost");
    public static readonly Counter<long> Sessions = Meter.CreateCounter<long>("rystem.smtp.sessions");
    public static readonly Counter<long> Messages = Meter.CreateCounter<long>("rystem.smtp.messages");
}

/// <summary>The SMTP server side of one connection (004). Only CR LF ends a line, every read has a deadline, nothing
/// sent too early is ever interpreted, and success is answered only after the handler has finished.</summary>
public sealed class SmtpSession(SmtpProfile profile, IInboundMailHandler handler, ICertificateSource certificates,
    TimeProvider time, ILogger logger)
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
        private int recipients, transactions, errors, unknown, idle;

        public async Task RunAsync()
        {
            using var expiry = new CancellationTokenSource(profile.SessionLifetime, owner.Time);
            lifetime = CancellationTokenSource.CreateLinkedTokenSource(abort, expiry.Token);
            stream = new NetworkStream(socket, ownsSocket: false);
            var reason = "closed";
            try
            {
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
            var parsed = SmtpCommandParser.Parse(await LineAsync());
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
            var envelope = new InboundEnvelope(id, client, hello, secured, command.Path!.Address);
            var started = await TryAsync(() => owner.Handler.BeginAsync(envelope, lifetime.Token),
                new InboundStart(Failure, null));
            if (started.Reply.IsSuccess) transaction = started.Transaction;
            await SendAsync(started.Reply);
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
            await SendAsync(reply);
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
            await SendAsync(new(354, null, "End data with <CR><LF>.<CR><LF>"));
            var current = transaction;
            Forget();
            using var message = new MessageBuffer(profile.MemoryBufferBytes, profile.BufferDirectory);
            var reply = await ReadDataAsync(message) ?? await TryAsync(async () =>
            {
                await using var content = message.OpenRead();
                return await current.AcceptAsync(content, lifetime.Token);
            }, Failure);
            idle = 0;
            SmtpMetrics.Messages.Add(1, new KeyValuePair<string, object?>("reply", reply.Code / 100 + "xx"));
            owner.Logger.LogInformation("SMTP session {Session}: message answered {Code}.", id, reply.Code);
            await SendAsync(reply);
        }

        /// <returns>Null when the message is complete and within its limits, otherwise the refusal.</returns>
        private async Task<SmtpReply?> ReadDataAsync(MessageBuffer message)
        {
            var decoder = new SmtpDataDecoder(profile.MaximumMessageBytes);
            // Beyond this the sender is not listening to the size limit; the rest is not read.
            var abandon = profile.MaximumMessageBytes + 65536;
            using var expiry = new CancellationTokenSource(profile.DataDeadline, owner.Time);
            using var whole = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, expiry.Token);
            while (true)
            {
                if (expiry.IsCancellationRequested) throw new Ending("timeout", TimedOut);
                if (start == end && !await FillAsync(profile.DataTimeout, whole.Token))
                    throw new Ending("closed_in_data");
                SmtpDataStatus status;
                int consumed;
                try { status = decoder.Decode(input.AsSpan(start, end - start), message, out consumed); }
                catch (IOException)
                {
                    // The buffer could not take it, a full disk for example; the sender tries again.
                    throw new Ending("buffer_failed", Failure);
                }
                start += consumed;
                if (status == SmtpDataStatus.Violation)
                    throw new Ending("smuggling", new(554, "5.6.0", "Bare line breaks and NUL are not accepted"));
                if (status == SmtpDataStatus.Complete) break;
                if (decoder.Length > abandon) throw new Ending("oversized", TooLarge);
            }
            return decoder.Problem switch
            {
                SmtpDataProblem.None => null,
                SmtpDataProblem.LineTooLong => new(500, "5.5.2", "Line too long"),
                SmtpDataProblem.HeaderTooLarge or SmtpDataProblem.TooManyHeaders => new(552, "5.3.4", "Message header too large"),
                _ => TooLarge
            };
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
            hello = null;
            Forget();
            start = end = 0;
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
        private async Task<byte[]> LineAsync()
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            deadline.CancelAfter(profile.CommandTimeout);
            while (true)
            {
                var status = SmtpCommandParser.FindLine(input.AsSpan(start, end - start), out var length);
                switch (status)
                {
                    case SmtpLineStatus.Complete:
                        if (draining.IsCancellationRequested) throw new Ending("draining", Unavailable);
                        var line = input.AsSpan(start, length).ToArray();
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
                    throw draining.IsCancellationRequested
                        ? new Ending("draining", Unavailable)
                        : new Ending("timeout", TimedOut);
                }
            }
        }

        private async Task<bool> FillAsync(TimeSpan timeout, CancellationToken ct)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(timeout);
            try { return await ReadAsync(deadline.Token); }
            catch (OperationCanceledException) when (!lifetime.IsCancellationRequested)
            {
                throw new Ending("timeout", TimedOut);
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
    private IInboundMailHandler Handler => handler;
    private ICertificateSource Certificates => certificates;
    private TimeProvider Time => time;
    private ILogger Logger => logger;
}
