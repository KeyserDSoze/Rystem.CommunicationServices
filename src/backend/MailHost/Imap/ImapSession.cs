using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using Rystem.CommunicationServices.Business.Mail.Authentication;
using Rystem.CommunicationServices.Business.Mail.Certificates;
using Rystem.CommunicationServices.Business.Mail.Mailboxes;
using Rystem.CommunicationServices.Domains.Mail.Authentication;
using Rystem.CommunicationServices.Domains.Mail.Imap;
using Rystem.CommunicationServices.Infrastructures.Certificates;

namespace Rystem.CommunicationServices.MailHost.Imap;

/// <summary>The server side of one connection (009): TLS first, then commands one at a time. Every wait has a
/// deadline, every argument is bounded, and a signed-in session is looked at again while it lasts.</summary>
internal sealed partial class ImapSession(ImapServer server, Socket socket, IPAddress client, CancellationToken draining,
    CancellationToken abort)
{
    private const int LineBeforeSignIn = 8 * 1024, LineAfterSignIn = 64 * 1024, LiteralBeforeSignIn = 1024;
    private const int LiteralsAfterSignIn = 64 * 1024, MaximumLiterals = 32, MaximumDiscard = 256 * 1024;
    private const int MaximumNonSynchronizing = 4096, MaximumBadCommands = 10, MaximumFailures = 3, MaximumSasl = 1024;
    private const int MaximumBearerSasl = 6144;
    private const string Offered = "IMAP4rev1 LITERAL- SASL-IR";
    private const string BeforeSignIn = Offered + " AUTH=PLAIN AUTH=OAUTHBEARER AUTH=XOAUTH2 ID";
    private const string AfterSignIn = Offered +
        " ID IDLE NAMESPACE UNSELECT CHILDREN UIDPLUS MOVE SPECIAL-USE QUOTA QUOTA=RES-STORAGE QUOTA=RES-MESSAGE";
    // How long a session goes on without a check that succeeded (009-AC-04).
    private static readonly TimeSpan UncheckedGrace = TimeSpan.FromSeconds(60);

    private readonly string id = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));
    private readonly TaskCompletionSource drain = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource stop = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ImapResponse response = new();
    private ImapConnection connection = null!;
    private MailIdentity? identity;
    private IDisposable? lease;
    private long appendLimit, loginBy, checkedAt, attemptedAt;
    // The last check could not be made.
    private bool unverified;
    // What reads, writes and queries obey: the end of the process, or of the right to run the current command.
    private CancellationToken cancel;
    private int bad, failures;
    // Inside a literal that was announced: nothing else can be said, only the connection closed.
    private bool streaming;

    private ImapOptions Options => server.Options;
    private IMailboxStore Store => server.Store;
    private TimeProvider Time => server.Time;
    private TimeSpan TransferTimeout => Options.TransferTimeout;

    /// <summary>Why a session ended: a word for the log and possibly a last BYE.</summary>
    private sealed class Ending(string reason, string? goodbye = null) : Exception
    {
        public string Reason { get; } = reason;
        public string? Goodbye { get; } = goodbye;
    }

    private static Ending Draining => new("draining", "Server shutting down");
    private static Ending Autologout => new("timeout", "Autologout; idle for too long");

    public async Task RunAsync()
    {
        using var draining_ = draining.Register(() => drain.TrySetResult());
        using var abort_ = abort.Register(() => stop.TrySetResult());
        cancel = abort;
        var reason = "closed";
        await using var network = new NetworkStream(socket, ownsSocket: false);
        await using var tls = new SslStream(network, leaveInnerStreamOpen: false);
        try
        {
            loginBy = Time.GetTimestamp() + (long)(Options.LoginTimeout.TotalSeconds * Time.TimestampFrequency);
            using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(abort, draining))
            {
                deadline.CancelAfter(Options.LoginTimeout < TimeSpan.FromSeconds(30) ? Options.LoginTimeout : TimeSpan.FromSeconds(30));
                await tls.AuthenticateAsServerAsync(TlsServerOptions.Selection(server.Certificates, CertificateUsage.Imap), null,
                    deadline.Token);
            }
            connection = new(tls);
            try
            {
                await UntaggedAsync($"OK [CAPABILITY {BeforeSignIn}] Ready");
                await FlushAsync();
                while (await CommandAsync()) { }
                reason = "logout";
            }
            catch (Ending ending)
            {
                reason = ending.Reason;
                if (ending.Goodbye is { } goodbye && !streaming) await LastWordAsync(tls, goodbye);
            }
            finally { connection.Abandon(); }
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or AuthenticationException
            or ObjectDisposedException or TimeoutException)
        {
            reason = ex is AuthenticationException ? "tls_failed" : "connection_lost";
        }
        catch (Exception ex)
        {
            reason = "failed";
            // Only the type: a message could carry what the client sent or what is stored.
            server.Logger.LogError("IMAP session {Session} failed: {Error}.", id, ex.GetType().Name);
        }
        finally
        {
            Deselect();
            lease?.Dispose();
            ImapMetrics.Sessions.Add(1, new KeyValuePair<string, object?>("ended", reason));
            server.Logger.LogDebug("IMAP session {Session} ended: {Reason}.", id, reason);
        }
    }

    // A BYE before closing. Unread input would turn the close into a reset that loses it, so sending is closed first
    // and a little of the rest is thrown away.
    private async Task LastWordAsync(SslStream tls, string goodbye)
    {
        try
        {
            connection.Discard();
            await UntaggedAsync("BYE " + goodbye);
            await FlushAsync();
            await tls.ShutdownAsync().WaitAsync(TimeSpan.FromSeconds(1));
            socket.Shutdown(SocketShutdown.Send);
            var until = Task.Delay(TimeSpan.FromSeconds(1));
            for (var read = 0; read < 256 * 1024;)
            {
                connection.Consume(connection.Buffered.Length);
                var reading = connection.ReadAsync();
                if (await Task.WhenAny(reading, until) != reading || !await connection.CompleteReadAsync()) break;
                read += connection.Buffered.Length;
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or TimeoutException
            or InvalidOperationException or NotSupportedException) { }
    }

    private Task WriteAsync(ReadOnlyMemory<byte> data) => connection.WriteAsync(data, TransferTimeout, cancel);
    private Task FlushAsync() => connection.FlushAsync(TransferTimeout, cancel);

    /// <summary>Writes what the response builder holds.</summary>
    private async Task SendAsync()
    {
        await WriteAsync(response.Written);
        response.Clear();
    }

    private Task UntaggedAsync(string syntax)
    {
        response.Raw("* ").Raw(syntax).End();
        return SendAsync();
    }

    private async Task TaggedAsync(string tag, string syntax)
    {
        response.Raw(tag).Raw(" ").Raw(syntax).End();
        await SendAsync();
        await FlushAsync();
    }

    private Task OkAsync(string tag, string text)
    {
        bad = 0;
        return TaggedAsync(tag, "OK " + text);
    }

    private Task NoAsync(string tag, string text)
    {
        bad = 0;
        return TaggedAsync(tag, "NO " + text);
    }

    private async Task BadAsync(string? tag, string text)
    {
        if (tag is null)
        {
            await UntaggedAsync("BAD " + text);
            await FlushAsync();
        }
        else await TaggedAsync(tag, "BAD " + text);
        if (++bad >= MaximumBadCommands) throw new Ending("bad_commands", "Too many bad commands");
    }

    private TimeSpan Remaining(long deadline) =>
        deadline <= Time.GetTimestamp() ? TimeSpan.Zero : Time.GetElapsedTime(Time.GetTimestamp(), deadline);

    private long After(TimeSpan span) => Time.GetTimestamp() + (long)(span.TotalSeconds * Time.TimestampFrequency);

    /// <summary>Waits until the client has sent something, looking at the session meanwhile.</summary>
    /// <param name="other">Something else worth waking for; true is returned when it happened.</param>
    /// <param name="expired">Why the session ends when the deadline of a signed-in client passes.</param>
    private async Task<bool> WaitAsync(long deadline, Task? other = null, Ending? expired = null)
    {
        var reading = connection.ReadAsync();
        while (true)
        {
            // Before anything that returns: a session that is always busy is looked at all the same.
            if (identity is not null && UntilCheck <= TimeSpan.Zero)
            {
                await RevalidateAsync();
                continue;
            }
            var left = Remaining(deadline);
            if (reading.IsCompleted && !await connection.CompleteReadAsync()) throw new Ending("closed");
            if (left <= TimeSpan.Zero)
                throw identity is null ? new Ending("login_timeout", "Sign in took too long") : expired ?? Autologout;
            if (reading.IsCompleted) return false;
            if (other is { IsCompleted: true }) return true;
            if (draining.IsCancellationRequested) throw Draining;
            abort.ThrowIfCancellationRequested();
            if (identity is not null && UntilCheck < left) left = UntilCheck;
            using var timer = new CancellationTokenSource();
            var pause = Task.Delay((left > TimeSpan.Zero ? left : TimeSpan.Zero) + TimeSpan.FromMilliseconds(1), Time, timer.Token);
            await Task.WhenAny(other is null ? [reading, pause, drain.Task, stop.Task] : [reading, pause, drain.Task, stop.Task, other]);
            await timer.CancelAsync();
        }
    }

    // A check that failed is repeated after a few seconds, not at once.
    private TimeSpan Retry => Options.Revalidate > TimeSpan.Zero && Options.Revalidate < TimeSpan.FromSeconds(5)
        ? Options.Revalidate : TimeSpan.FromSeconds(5);

    private TimeSpan UntilCheck
    {
        get
        {
            var next = unverified ? Retry - Time.GetElapsedTime(attemptedAt)
                : (Options.Revalidate > TimeSpan.Zero ? Options.Revalidate : TimeSpan.FromSeconds(30)) -
                    Time.GetElapsedTime(checkedAt);
            return identity?.Expires - Time.GetUtcNow() is { } left && left < next ? left : next;
        }
    }

    private bool TokenEnded => identity?.Expires <= Time.GetUtcNow();

    /// <returns>Whether a command may run: the last check is recent enough and succeeded.</returns>
    private async Task<bool> VerifiedAsync()
    {
        if (TokenEnded || (unverified ? Time.GetElapsedTime(attemptedAt) >= Retry
                : Time.GetElapsedTime(checkedAt) >= Options.Revalidate))
            await RevalidateAsync();
        return !unverified;
    }

    /// <summary>Ends a session whose credential, user, mailbox, domain or organization may no longer be used
    /// (009-AC-04). While this cannot be told, commands are refused, and after a minute the session ends.</summary>
    private async Task RevalidateAsync()
    {
        attemptedAt = Time.GetTimestamp();
        bool current;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(abort);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        try { current = await server.Authenticator.IsCurrentAsync(identity!, MailScopes.Imap, deadline.Token); }
        catch (Exception ex) when (!abort.IsCancellationRequested)
        {
            server.Logger.LogWarning("IMAP session {Session} could not be checked: {Error}.", id, ex.GetType().Name);
            unverified = true;
            if (Time.GetElapsedTime(checkedAt) >= UncheckedGrace) throw new Ending("unchecked", "Session ended");
            return;
        }
        if (!current) throw new Ending("revoked", "Session ended");
        (checkedAt, unverified) = (attemptedAt, false);
    }

    /// <summary>Runs a command while watching what would make it pointless or forbidden: the client leaving, and the
    /// right to go on ending. Either cancels what the command is doing.</summary>
    private async Task WatchedAsync(Func<Task> command)
    {
        using var stopper = CancellationTokenSource.CreateLinkedTokenSource(abort);
        using var done = new CancellationTokenSource();
        cancel = stopper.Token;
        var watch = WatchAsync(stopper, done.Token);
        Ending? ending = null;
        try { await command(); }
        // What the watch found is why the command failed.
        catch (Exception) when (stopper.IsCancellationRequested && !abort.IsCancellationRequested) { }
        finally
        {
            await done.CancelAsync();
            ending = await watch;
            cancel = abort;
        }
        if (ending is not null) throw ending;
    }

    private async Task<Ending?> WatchAsync(CancellationTokenSource stopper, CancellationToken done)
    {
        // Input that arrives stays where it is for the next command; a read that brings nothing means the client left.
        var reading = connection.CanRead ? connection.ReadAsync() : null;
        while (!done.IsCancellationRequested)
        {
            if (reading is { IsCompleted: true })
            {
                if (!reading.IsCompletedSuccessfully || reading.Result == 0)
                {
                    await stopper.CancelAsync();
                    return new Ending("connection_lost");
                }
                reading = null;
            }
            if (UntilCheck <= TimeSpan.Zero)
            {
                try { await RevalidateAsync(); }
                catch (Ending ending)
                {
                    await stopper.CancelAsync();
                    return ending;
                }
                continue;
            }
            using var timer = CancellationTokenSource.CreateLinkedTokenSource(done);
            var pause = Task.Delay(UntilCheck + TimeSpan.FromMilliseconds(1), Time, timer.Token);
            await Task.WhenAny(reading is null ? [pause] : [pause, reading]);
            await timer.CancelAsync();
        }
        return null;
    }

    /// <returns>A line without its CR LF, or null when it holds a bare line break or NUL.</returns>
    private async Task<byte[]?> LineAsync(int maximum, long deadline)
    {
        var line = new MemoryStream();
        while (true)
        {
            var buffered = connection.Buffered;
            var feed = buffered.IndexOf((byte)'\n');
            var take = feed < 0 ? buffered.Length : feed + 1;
            line.Write(buffered[..take]);
            connection.Consume(take);
            var bytes = line.GetBuffer().AsSpan(0, (int)line.Length);
            if (feed >= 0 && bytes.Length >= 2 && bytes[^2] == '\r')
            {
                if (bytes.Length - 2 > maximum) break;
                var content = bytes[..^2].ToArray();
                if (!content.AsSpan().ContainsAny((byte)'\r', (byte)'\n', (byte)0)) return content;
                // Octets announced without waiting would be read as commands once the line that announced them is
                // refused.
                if (content.AsSpan().IndexOf("+}"u8) >= 0) throw new Ending("rejected_literal", "Invalid characters");
                return null;
            }
            if (bytes.Length > maximum + 1) break;
            // A bare line feed is part of a line that will be refused.
            if (connection.Buffered.IsEmpty) await WaitAsync(deadline);
        }
        throw new Ending("line_too_long", "Line too long");
    }

    /// <summary>When a literal has to be complete: before signing in, within the time allowed to sign in; afterwards,
    /// one deadline for all of it, at the minimum rate.</summary>
    private long LiteralDeadline(long start, long size) => identity is null ? loginBy
        : start + (long)((TransferTimeout.TotalSeconds + (double)size / Options.MinimumTransferRate) * Time.TimestampFrequency);

    private static Ending TooSlow => new("transfer_too_slow", "Transfer took too long");

    /// <summary>Waits for the next piece of a literal: each within the time for one read, all within the deadline.</summary>
    private async Task PieceAsync(long deadline)
    {
        if (Remaining(deadline) <= TimeSpan.Zero)
            throw identity is null ? new Ending("login_timeout", "Sign in took too long") : TooSlow;
        if (connection.Buffered.IsEmpty) await WaitAsync(Math.Min(After(TransferTimeout), deadline), expired: TooSlow);
    }

    private async Task<byte[]> LiteralAsync(int size, bool keep, long deadline)
    {
        var data = keep ? new byte[size] : [];
        for (var done = 0; done < size;)
        {
            await PieceAsync(deadline);
            var take = Math.Min(size - done, connection.Buffered.Length);
            if (keep) connection.Buffered[..take].CopyTo(data.AsSpan(done));
            connection.Consume(take);
            done += take;
        }
        return data;
    }

    private Task<byte[]?> CommandLineAsync(long deadline) =>
        LineAsync(identity is null ? LineBeforeSignIn : LineAfterSignIn, deadline);

    /// <summary>Reads one command with its literals and runs it.</summary>
    private async Task<bool> CommandAsync()
    {
        // A client that never stops sending commands is not waited for, so the time to sign in is checked here too.
        if (identity is null && Remaining(loginBy) <= TimeSpan.Zero) throw new Ending("login_timeout", "Sign in took too long");
        var deadline = identity is null ? loginBy : After(Options.IdleTimeout);
        var line = await CommandLineAsync(deadline);
        var parts = new List<ImapPart>();
        string? refused = null, tag = null;
        long literals = 0, text = 0, discarded = 0, literalsFrom = 0;
        while (true)
        {
            if (line is null)
            {
                await BadAsync(tag ?? TagOf(parts), "Invalid characters");
                return true;
            }
            if (parts.Count == 0) tag = TagOf([new(line, false)]);
            text += line.Length;
            if (text > (identity is null ? LineBeforeSignIn : LineAfterSignIn)) throw new Ending("line_too_long", "Line too long");
            if (ImapCommandParser.FindLiteral(line) is not { } literal)
            {
                parts.Add(new(line, false));
                break;
            }
            // LITERAL- (RFC 7888): beyond 4096 octets a client has to wait to be asked.
            if (literal.NonSynchronizing && literal.Size > MaximumNonSynchronizing)
                throw new Ending("literal_too_large", "Literal too large");
            parts.Add(new(line.AsMemory(0, literal.Start), false));
            if (identity is not null && refused is null && ImapCommandParser.ParseAppend(parts) is { } append && tag is not null)
                return await AppendAsync(tag, append, literal);
            literals += literal.Size;
            if (refused is null && (parts.Count / 2 >= MaximumLiterals ||
                    literals > (identity is null ? LiteralBeforeSignIn : LiteralsAfterSignIn)))
            {
                // What is already on its way has to be read; before signing in there is no patience for it.
                if (literal.NonSynchronizing && (identity is null || literal.Size > LiteralBeforeSignIn))
                    throw new Ending("literal_too_large", "Literal too large");
                refused = "Literal too large";
            }
            if (!literal.NonSynchronizing)
            {
                if (refused is not null) break;
                response.Raw("+ Ready").End();
                await SendAsync();
                await FlushAsync();
            }
            if (refused is not null && (discarded += literal.Size) > MaximumDiscard)
                throw new Ending("literal_too_large", "Literal too large");
            if (literalsFrom == 0) literalsFrom = Time.GetTimestamp();
            var data = await LiteralAsync((int)literal.Size, refused is null, LiteralDeadline(literalsFrom, literals));
            parts.Add(new(data, true));
            line = await CommandLineAsync(deadline);
        }
        if (refused is not null)
        {
            await BadAsync(tag, refused);
            return true;
        }
        var parsed = ImapCommandParser.Parse(parts);
        switch (parsed.Error)
        {
            case ImapParseError.BadCharset:
                await NoAsync(parsed.Tag!, "[BADCHARSET (US-ASCII UTF-8)] Unsupported character set");
                return true;
            case ImapParseError.UnknownCommand:
                await BadAsync(parsed.Tag, "Unknown command");
                return true;
            case ImapParseError.Syntax:
                await BadAsync(parsed.Tag, "Invalid command");
                return true;
        }
        return await RunAsync(parsed.Tag!, parsed.Command!);
    }

    private static string? TagOf(IReadOnlyList<ImapPart> parts) => parts.Count == 0 ? null : ImapCommandParser.Parse(parts).Tag;

    private async Task<bool> RunAsync(string tag, ImapCommand command)
    {
        var allowed = command.Verb switch
        {
            ImapVerb.Capability or ImapVerb.Noop or ImapVerb.Logout or ImapVerb.Id => true,
            ImapVerb.Authenticate or ImapVerb.Login => identity is null,
            ImapVerb.Check or ImapVerb.Close or ImapVerb.Expunge or ImapVerb.Search or ImapVerb.Fetch or ImapVerb.Store
                or ImapVerb.Copy or ImapVerb.Move or ImapVerb.Unselect => identity is not null && Selected,
            _ => identity is not null
        };
        if (!allowed)
        {
            await BadAsync(tag, "Command not allowed now");
            return true;
        }
        if (identity is not null && command.Verb != ImapVerb.Logout && !await VerifiedAsync())
        {
            await NoAsync(tag, "[UNAVAILABLE] Temporary failure, try again later");
            return true;
        }
        try
        {
            switch (command.Verb)
            {
                case ImapVerb.Capability:
                    await UntaggedAsync("CAPABILITY " + Capabilities);
                    await OkAsync(tag, "CAPABILITY completed");
                    break;
                case ImapVerb.Logout:
                    await UntaggedAsync("BYE Logging out");
                    await OkAsync(tag, "LOGOUT completed");
                    return false;
                case ImapVerb.Id:
                    await UntaggedAsync("ID (\"name\" \"Rystem\")");
                    await OkAsync(tag, "ID completed");
                    break;
                case ImapVerb.Login:
                    await SignInAsync(tag, command.User, command.Secret);
                    break;
                case ImapVerb.Authenticate:
                    await AuthenticateAsync(tag, command);
                    break;
                case ImapVerb.Idle:
                    await IdleAsync(tag);
                    break;
                default:
                    // Before signing in only NOOP gets here, and there is nothing to watch.
                    if (identity is null) await MailboxCommandAsync(tag, command);
                    else await WatchedAsync(() => MailboxCommandAsync(tag, command));
                    break;
            }
        }
        catch (MailStoreException ex) when (!streaming)
        {
            response.Clear();
            await NoAsync(tag, Refusal(ex.Failure));
        }
        catch (Exception ex) when (ex is not (Ending or OperationCanceledException or IOException or SocketException) && !streaming)
        {
            server.Logger.LogWarning("IMAP session {Session}: a command failed: {Error}.", id, ex.GetType().Name);
            response.Clear();
            await NoAsync(tag, "[UNAVAILABLE] Temporary failure, try again later");
        }
        return true;
    }

    private static string Refusal(MailStoreFailure failure) => failure switch
    {
        MailStoreFailure.Denied => "[NOPERM] Permission denied",
        MailStoreFailure.NotFound => "[NONEXISTENT] No such mailbox or message",
        MailStoreFailure.Exists => "[ALREADYEXISTS] The mailbox exists",
        MailStoreFailure.LimitReached => "[LIMIT] A limit is reached",
        MailStoreFailure.OverQuota => "[OVERQUOTA] The mailbox is full",
        MailStoreFailure.TooLarge => "[TOOBIG] The message is too large",
        MailStoreFailure.ScanUnavailable or MailStoreFailure.ContentUnavailable => "[UNAVAILABLE] Temporary failure, try again later",
        MailStoreFailure.Infected => "[CANNOT] The content is not accepted",
        _ => "[CANNOT] Not possible"
    };

    private string Capabilities => identity is null ? BeforeSignIn : AfterSignIn + " APPENDLIMIT=" + appendLimit;

    private async Task AuthenticateAsync(string tag, ImapCommand command)
    {
        var token = command.Argument is "OAUTHBEARER" or "XOAUTH2";
        if (command.Argument != "PLAIN" && !token)
        {
            await NoAsync(tag, "[CANNOT] Unsupported authentication mechanism");
            return;
        }
        var text = command.InitialResponse;
        if (text is null)
        {
            response.Raw("+ ").End();
            await SendAsync();
            await FlushAsync();
            var line = await CommandLineAsync(loginBy);
            text = line is null ? "*" : Encoding.Latin1.GetString(line);
        }
        if (SaslText.Decode(text, token ? MaximumBearerSasl : MaximumSasl) is not { } message)
        {
            await BadAsync(tag, "Authentication cancelled");
            return;
        }
        var credentials = command.Argument switch
        {
            "OAUTHBEARER" => SaslBearer.ParseOAuthBearer(message),
            "XOAUTH2" => SaslBearer.ParseXOAuth2(message),
            _ => SaslPlain.Parse(message)
        };
        CryptographicOperations.ZeroMemory(message);
        if (credentials is null) await FailedAsync(tag, MailAuthStatus.Failed);
        else await SignInAsync(tag, credentials.User, credentials.Secret, token);
    }

    private async Task SignInAsync(string tag, string user, string secret, bool token = false)
    {
        MailAuthResult result;
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(abort);
            deadline.CancelAfter(TimeSpan.FromSeconds(15));
            result = token
                ? await server.Authenticator.AuthenticateTokenAsync(user, secret, MailScopes.Imap, client, deadline.Token)
                : await server.Authenticator.AuthenticateAsync(user, secret, MailScopes.Imap, client, deadline.Token);
        }
        catch (Exception ex) when (!abort.IsCancellationRequested)
        {
            server.Logger.LogWarning("IMAP session {Session}: authentication is unavailable: {Error}.", id, ex.GetType().Name);
            result = new(MailAuthStatus.Unavailable);
        }
        ImapMetrics.Authentications.Add(1, new KeyValuePair<string, object?>("result", result.Status.ToString().ToLowerInvariant()));
        if (result.Status != MailAuthStatus.Success)
        {
            // RFC 7628: the error comes first, and the client answers it before the tagged reply.
            if (token && result.Status == MailAuthStatus.Failed)
            {
                response.Raw("+ " + SaslBearer.InvalidToken).End();
                await SendAsync();
                await FlushAsync();
                await CommandLineAsync(loginBy);
            }
            await FailedAsync(tag, result.Status);
            return;
        }
        var signedIn = result.Identity!;
        var held = server.EnterPrincipal(signedIn.PrincipalId);
        if (held is null)
        {
            await NoAsync(tag, "[LIMIT] Too many connections");
            return;
        }
        try
        {
            var personal = (await Store.ListAsync(signedIn.TenantId, signedIn.PrincipalId, abort))
                .FirstOrDefault(x => x.Address == signedIn.Address) ?? throw new MailStoreException(MailStoreFailure.Denied);
            appendLimit = Math.Min(Options.MaximumAppendBytes,
                await Store.GetAppendLimitAsync(new(signedIn.TenantId, signedIn.PrincipalId, personal.MailboxId), abort));
        }
        catch
        {
            held.Dispose();
            throw;
        }
        (identity, lease, checkedAt) = (signedIn, held, Time.GetTimestamp());
        await OkAsync(tag, $"[CAPABILITY {Capabilities}] Signed in");
    }

    // Guessing is slowed down and then sent away; every node also counts (009-FR-008).
    private async Task FailedAsync(string tag, MailAuthStatus status)
    {
        if (status == MailAuthStatus.Unavailable)
        {
            await NoAsync(tag, "[UNAVAILABLE] Temporary failure, try again later");
            return;
        }
        failures++;
        await Task.Delay(Options.FailureDelay * failures, Time, abort);
        await NoAsync(tag, status == MailAuthStatus.Throttled
            ? "[LIMIT] Too many attempts, try again later" : "[AUTHENTICATIONFAILED] Authentication failed");
        if (failures >= MaximumFailures) throw new Ending("authentication_failures", "Too many failures");
    }
}
