using System.Net;

namespace Rystem.CommunicationServices.Client;

/// <summary>Client of the public email API. Thread safe: keep one for the application.</summary>
public sealed class RystemEmailClient : IRystemEmailClient, IRystemUploadClient, IDisposable
{
    /// <summary>The name of the <see cref="HttpClient"/> registered by <c>AddRystemEmailClient</c>.</summary>
    public const string HttpClientName = "Rystem.CommunicationServices.Client";

    private const string Messages = "api/email/messages";
    private const string Uploads = "api/email/uploads";
    private readonly ClientSettings settings;
    private readonly ServiceTransport transport;
    private readonly HttpClient? owned;
    private readonly SemaphoreSlim uploadPlaces;
    private readonly SemaphoreSlim sendsWithFiles;

    /// <summary>A client with a connection of its own, which follows no redirect.</summary>
    public RystemEmailClient(RystemClientOptions options)
    {
        settings = ClientSettings.From(options);
        (uploadPlaces, sendsWithFiles) = (new(settings.UploadConcurrency), new(settings.UploadConcurrency));
        owned = new HttpClient(CreateHandler()) { Timeout = Timeout.InfiniteTimeSpan };
        transport = new(owned, settings);
    }

    /// <summary>A client over a handler of the caller, for a proxy, a client certificate or handlers of its own. The
    /// caller keeps the handler and disposes it. The client turns automatic redirects off on the handler, found through
    /// its <see cref="DelegatingHandler"/> chain; a handler of another kind must not follow redirects itself.</summary>
    /// <exception cref="ArgumentException">The handler follows redirects and was used already.</exception>
    public RystemEmailClient(HttpMessageHandler handler, RystemClientOptions options)
    {
        ArgumentNullException.ThrowIfNull(handler);
        settings = ClientSettings.From(options);
        FollowNoRedirect(handler);
        (uploadPlaces, sendsWithFiles) = (new(settings.UploadConcurrency), new(settings.UploadConcurrency));
        owned = new HttpClient(handler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };
        transport = new(owned, settings);
    }

    // For the registration in dependency injection, whose HttpClient the factory owns.
    internal RystemEmailClient(HttpClient httpClient, RystemClientOptions options)
    {
        settings = ClientSettings.From(options);
        (uploadPlaces, sendsWithFiles) = (new(settings.UploadConcurrency), new(settings.UploadConcurrency));
        transport = new(httpClient, settings);
    }

    internal static SocketsHttpHandler CreateHandler() => new()
    {
        AllowAutoRedirect = false, UseCookies = false, PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    };

    /// <summary>A send that followed a redirect would hand the message and its key to whoever the redirect names.</summary>
    internal static void FollowNoRedirect(HttpMessageHandler? handler)
    {
        while (handler is DelegatingHandler delegating) handler = delegating.InnerHandler;
        try
        {
            if (handler is SocketsHttpHandler { AllowAutoRedirect: true } sockets) sockets.AllowAutoRedirect = false;
            if (handler is HttpClientHandler { AllowAutoRedirect: true } classic) classic.AllowAutoRedirect = false;
        }
        catch (InvalidOperationException ex)
        {
            throw new ArgumentException(
                "The handler follows redirects and was used already: set AllowAutoRedirect to false before its first request.",
                nameof(handler), ex);
        }
    }

    /// <inheritdoc/>
    public async Task<SendReceipt> SendAsync(EmailMessage message, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        var idempotencyKey = message.IdempotencyKey is { } chosen ? IdempotencyKey.Require(chosen) : IdempotencyKey.New();
        // Everything that can be refused here is, before anything is sent. Nothing of the message is read after this,
        // so the caller may reuse its lists and objects as soon as this method returns its task.
        var files = SourceFile.From(message.Attachments);
        var content = RequestJson.Message(message);
        var sender = files.Any(x => x.Attachment.UploadId is null) ? new UploadSender(message.SenderId, message.From) : null;
        var outcome = new Outcome();
        var turn = false;
        try
        {
            foreach (var file in files) await file.MeasureAsync(cancellationToken).ConfigureAwait(false);
            // An uploaded file counts against a quota of the API key until a message names it. Only a few sends have
            // files up at once, so that they finish one after another instead of filling the quota with none complete.
            if (sender is not null)
            {
                await sendsWithFiles.WaitAsync(cancellationToken).ConfigureAwait(false);
                turn = true;
            }
            var apiKey = await settings.KeyAsync(cancellationToken).ConfigureAwait(false);
            var suffix = "";
            bool uploadedAgain = false, checkedAgain = false;
            while (true)
            {
                var body = files.Length == 0 ? content : RequestJson.WithUploads(content,
                    await UploadAllAsync(files, sender, idempotencyKey, suffix, apiKey, outcome, cancellationToken)
                        .ConfigureAwait(false));
                try
                {
                    return await transport.ExecuteAsync(new ServiceCall<SendReceipt>
                    {
                        Method = HttpMethod.Post, Path = Messages, ApiKey = apiKey, IdempotencyKey = idempotencyKey,
                        Content = _ => new(new MessageContent(body)), Succeeded = status => status == HttpStatusCode.Accepted,
                        Read = root => ResponseJson.Receipt(root, idempotencyKey)
                    }, outcome, cancellationToken).ConfigureAwait(false);
                }
                // An upload this operation can make again: once, because it was gone, or once as a new one, because
                // the file has to be checked now.
                catch (RystemApiException error) when (sender is not null &&
                    (error.ErrorCode == RystemErrorCode.UploadUnavailable && !uploadedAgain ||
                        error.ErrorCode == RystemErrorCode.AttachmentScanRequired && !checkedAgain))
                {
                    if (error.ErrorCode == RystemErrorCode.UploadUnavailable) uploadedAgain = true;
                    else (checkedAgain, suffix) = (true, ".scan");
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw new RystemOperationCanceledException(cancellationToken)
            {
                IdempotencyKey = idempotencyKey, MayHaveBeenAccepted = outcome.MayHaveBeenAccepted
            };
        }
        finally
        {
            if (turn) sendsWithFiles.Release();
        }
    }

    private async Task<Guid[]> UploadAllAsync(SourceFile[] files, UploadSender? sender, string messageKey, string suffix,
        string apiKey, Outcome message, CancellationToken ct)
    {
        var uploads = new Guid[files.Length];
        // The first failure cancels the others and is the one thrown.
        await Parallel.ForEachAsync(files,
            new ParallelOptions { MaxDegreeOfParallelism = settings.UploadConcurrency, CancellationToken = ct },
            async (file, token) =>
            {
                var position = file.Position!.Value;
                if (file.Attachment.UploadId is { } made)
                {
                    uploads[position] = made;
                    return;
                }
                try
                {
                    uploads[position] = (await UploadFileAsync(file, sender!,
                        SourceFile.UploadKey(messageKey, position) + suffix, apiKey, new Outcome(), token)
                        .ConfigureAwait(false)).UploadId;
                }
                catch (RystemApiException error)
                {
                    throw error.ForAttachment(position, messageKey, message.MayHaveBeenAccepted);
                }
            }).ConfigureAwait(false);
        return uploads;
    }

    private Task<StagedUpload> UploadFileAsync(SourceFile file, UploadSender sender, string idempotencyKey, string apiKey,
        Outcome outcome, CancellationToken ct)
    {
        AttachmentContent? content = null;
        // More time for more bytes, at the lowest rate the service takes, up to the longest the caller allows.
        var scaled = settings.RequestTimeout + TimeSpan.FromSeconds(file.Length / (64d * 1024));
        return transport.ExecuteAsync(new ServiceCall<StagedUpload>
        {
            Method = HttpMethod.Post, Path = Uploads, ApiKey = apiKey, IdempotencyKey = idempotencyKey,
            Timeout = scaled < settings.UploadTimeout ? scaled : settings.UploadTimeout,
            // The service and its edge accept few uploads at once; a place frees only when a file has arrived.
            Places = uploadPlaces, BusyDelay = TimeSpan.FromSeconds(5),
            Headers = headers =>
            {
                // A refusal then arrives before the file is sent.
                headers.ExpectContinue = true;
                headers.Add("Rystem-Sender-Id", sender.SenderId.ToString("D"));
                headers.Add("Rystem-From", sender.HeaderFrom);
                headers.Add("Rystem-File-Name", Uri.EscapeDataString(file.Attachment.FileName!));
                headers.Add("Rystem-Content-SHA256", Convert.ToHexStringLower(file.Sha256));
            },
            Content = async token =>
            {
                content = new(await file.OpenAsync(token).ConfigureAwait(false), file);
                content.Headers.ContentType = new(file.Attachment.MediaType!);
                return content;
            },
            LocalFault = () => content?.Fault,
            Succeeded = status => status is HttpStatusCode.Created or HttpStatusCode.OK, Read = ResponseJson.Upload
        }, outcome, ct);
    }

    /// <inheritdoc/>
    public async Task<StagedUpload> UploadAsync(UploadSender sender, EmailAttachment attachment, string idempotencyKey,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sender);
        ArgumentNullException.ThrowIfNull(attachment);
        ArgumentNullException.ThrowIfNull(idempotencyKey);
        IdempotencyKey.Require(idempotencyKey);
        if (attachment.UploadId is not null)
            throw new ArgumentException("This attachment is an upload already.", nameof(attachment));
        var file = new SourceFile(attachment, null);
        file.RequireName();
        var outcome = new Outcome();
        try
        {
            await file.MeasureAsync(cancellationToken).ConfigureAwait(false);
            var apiKey = await settings.KeyAsync(cancellationToken).ConfigureAwait(false);
            return await UploadFileAsync(file, sender, idempotencyKey, apiKey, outcome, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw new RystemOperationCanceledException(cancellationToken)
            {
                IdempotencyKey = idempotencyKey, MayHaveBeenAccepted = outcome.MayHaveBeenAccepted
            };
        }
    }

    /// <inheritdoc/>
    public async Task<StagedUpload?> GetUploadAsync(Guid uploadId, CancellationToken cancellationToken = default)
    {
        try
        {
            return await ReadAsync($"{Uploads}/{uploadId:D}", ResponseJson.Upload, cancellationToken).ConfigureAwait(false);
        }
        catch (RystemApiException error) when (error.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    /// <inheritdoc/>
    public async Task<bool> DeleteUploadAsync(Guid uploadId, CancellationToken cancellationToken = default)
    {
        try
        {
            return await CallAsync(HttpMethod.Delete, $"{Uploads}/{uploadId:D}", HttpStatusCode.NoContent, _ => true,
                cancellationToken).ConfigureAwait(false);
        }
        catch (RystemApiException error) when (error.StatusCode == HttpStatusCode.NotFound)
        {
            return false;
        }
    }

    /// <inheritdoc/>
    public Task<MessageStatus> GetStatusAsync(Guid messageId, CancellationToken cancellationToken = default) =>
        ReadAsync($"{Messages}/{messageId:D}", ResponseJson.Status, cancellationToken);

    /// <inheritdoc/>
    public Task<EmailEventPage> GetEventsAsync(Guid messageId, int after = 0, int limit = 100,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(after);
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(limit, 100);
        return ReadAsync(FormattableString.Invariant($"{Messages}/{messageId:D}/events?after={after}&limit={limit}"),
            ResponseJson.Events, cancellationToken);
    }

    private Task<T> ReadAsync<T>(string path, Func<System.Text.Json.JsonElement, T> read, CancellationToken ct) =>
        CallAsync(HttpMethod.Get, path, HttpStatusCode.OK, read, ct);

    // Reading and deleting can be repeated, so they are retried as a send is.
    private async Task<T> CallAsync<T>(HttpMethod method, string path, HttpStatusCode success,
        Func<System.Text.Json.JsonElement, T> read, CancellationToken ct)
    {
        var apiKey = await settings.KeyAsync(ct).ConfigureAwait(false);
        return await transport.ExecuteAsync(new ServiceCall<T>
        {
            Method = method, Path = path, ApiKey = apiKey, Succeeded = status => status == success, Read = read
        }, new Outcome(), ct).ConfigureAwait(false);
    }

    /// <summary>Releases the connections of a client that created them.</summary>
    public void Dispose() => owned?.Dispose();
}
