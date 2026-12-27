namespace Rystem.CommunicationServices.Domains.Mail;

/// <summary>When a refused webhook is sent again (003-FR-013): ten attempts over about 75 hours.</summary>
public static class WebhookRetrySchedule
{
    public const int MaximumAttempts = 10;
    public static readonly TimeSpan MaximumRetryAfter = TimeSpan.FromHours(24);
    private static readonly int[] Seconds = [5, 300, 1800, 7200, 18000, 36000, 50400, 72000, 86400];

    /// <param name="attempts">Attempts already made, at least one.</param>
    /// <param name="sample">A uniform value from 0 to 1, up to 10% added.</param>
    /// <param name="retryAfter">What a 429 or 503 asked for; it only lengthens, up to a day.</param>
    /// <returns>The wait before the next attempt, or null when none is left.</returns>
    public static TimeSpan? Delay(int attempts, double sample, TimeSpan? retryAfter = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(attempts, 1);
        if (sample is < 0 or > 1) throw new ArgumentOutOfRangeException(nameof(sample));
        if (attempts >= MaximumAttempts) return null;
        var delay = TimeSpan.FromSeconds(Math.Round(Seconds[attempts - 1] * (1 + 0.1 * sample), 3));
        if (retryAfter is not { } asked || asked <= delay) return delay;
        var capped = asked < MaximumRetryAfter ? asked : MaximumRetryAfter;
        return capped > delay ? capped : delay;
    }
}
