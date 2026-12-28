namespace Rystem.CommunicationServices.Client;

/// <summary>Where the service is, how to authenticate and how patient to be. Read once, when the client is created.</summary>
public sealed class RystemClientOptions
{
    /// <summary>The HTTPS address of the service. It may have a path; it has no user information, query or fragment.</summary>
    public Uri? BaseAddress { get; set; }

    /// <summary>The API key. Set this or <see cref="ApiKeyProvider"/>.</summary>
    public string? ApiKey { get; set; }

    /// <summary>Asked once for each operation, so that a key can be rotated while the application runs. An operation
    /// keeps the key it started with. A new key starts a new idempotency space.</summary>
    public Func<CancellationToken, ValueTask<string>>? ApiKeyProvider { get; set; }

    /// <summary>How long one request may take. Default: 30 seconds.</summary>
    public TimeSpan RequestTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>The longest one upload request may take; smaller files get less, never less than
    /// <see cref="RequestTimeout"/>. Default: 5 minutes, which is what the service allows.</summary>
    public TimeSpan UploadTimeout { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>How long one call to the service may take with all its retries: the send, a status read, or one upload,
    /// from when it has its turn. A retry that could not start before it is not waited for. Default: 5 minutes.</summary>
    public TimeSpan OperationTimeout { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>Requests made for one call, the first included: 1 to 10. Default: 4.</summary>
    public int MaxAttempts { get; set; } = 4;

    /// <summary>The longest <c>Retry-After</c> that is waited for. A longer one is left to the caller. Default: 120 seconds.</summary>
    public TimeSpan MaxRetryAfter { get; set; } = TimeSpan.FromSeconds(120);

    /// <summary>Uploads in progress at once, over all the calls of the client: 1 or 2, a higher number being taken as
    /// 2, which is what the service accepts of one API key. It is also how many sends at once may have files uploaded
    /// that their message has not named yet. Others wait for their turn. On a link slower than about 1 Mbit/s use 1, so
    /// that no file is refused as too slow. Default: 2.</summary>
    public int UploadConcurrency { get; set; } = 2;

    /// <summary>The clock of timeouts and retry delays. Replace it to test without waiting.</summary>
    public TimeProvider TimeProvider { get; set; } = TimeProvider.System;
}
