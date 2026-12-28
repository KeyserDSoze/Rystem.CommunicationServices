namespace Rystem.CommunicationServices.Client;

/// <summary>The options as they were when the client was created, checked.</summary>
internal sealed record ClientSettings(Uri BaseAddress, Func<CancellationToken, ValueTask<string>> ApiKey, TimeSpan RequestTimeout,
    TimeSpan UploadTimeout, TimeSpan OperationTimeout, int MaxAttempts, TimeSpan MaxRetryAfter, int UploadConcurrency,
    TimeProvider Time)
{
    // The service refuses a third upload of one API key, so more would only be turned away.
    private const int UploadsOfOneKey = 2;

    public static ClientSettings From(RystemClientOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.BaseAddress is not { IsAbsoluteUri: true } address || address.Scheme != Uri.UriSchemeHttps ||
            address.UserInfo.Length > 0 || address.Query.Length > 0 || address.Fragment.Length > 0)
            throw new ArgumentException(
                "BaseAddress must be an absolute https address without user information, query or fragment.", nameof(options));
        if (options.ApiKey is null == options.ApiKeyProvider is null)
            throw new ArgumentException("Set ApiKey or ApiKeyProvider, one of the two.", nameof(options));
        if (options.ApiKey is { } fixedKey && !Usable(fixedKey))
            throw new ArgumentException("The API key is empty or has characters a key cannot have.", nameof(options));
        if (options.MaxAttempts is < 1 or > 10 || options.UploadConcurrency < 1 ||
            !Positive(options.RequestTimeout) || !Positive(options.UploadTimeout) || !Positive(options.OperationTimeout) ||
            options.MaxRetryAfter < TimeSpan.Zero || options.MaxRetryAfter > TimeSpan.FromDays(1))
            throw new ArgumentOutOfRangeException(nameof(options),
                "MaxAttempts is 1 to 10, UploadConcurrency at least 1, timeouts are positive and at most a day.");
        ArgumentNullException.ThrowIfNull(options.TimeProvider, nameof(options));
        var key = options.ApiKey;
        return new(address.AbsoluteUri.EndsWith('/') ? address : new Uri(address.AbsoluteUri + "/"),
            options.ApiKeyProvider ?? (_ => new(key!)), options.RequestTimeout, options.UploadTimeout, options.OperationTimeout,
            options.MaxAttempts, options.MaxRetryAfter, Math.Min(options.UploadConcurrency, UploadsOfOneKey), options.TimeProvider);
    }

    private static bool Positive(TimeSpan value) => value > TimeSpan.Zero && value <= TimeSpan.FromDays(1);

    private static bool Usable(string key) => key.Length is > 0 and <= 512 && key.All(c => c is > ' ' and < '\u007f');

    /// <summary>The key of one operation.</summary>
    public async ValueTask<string> KeyAsync(CancellationToken ct)
    {
        var key = await ApiKey(ct).ConfigureAwait(false);
        return key is not null && Usable(key)
            ? key
            : throw new InvalidOperationException("The API key is empty or has characters a key cannot have.");
    }
}
