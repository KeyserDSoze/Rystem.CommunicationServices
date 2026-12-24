namespace Rystem.CommunicationServices.Domains.Mail;

/// <summary>When a temporarily failed delivery is tried again (002-FR-016). The retry window ends it.</summary>
public static class RetrySchedule
{
    private static readonly int[] Minutes = [1, 5, 15, 30, 60, 120, 240];

    /// <param name="attempts">Attempts already made, at least one.</param>
    /// <param name="sample">A uniform value from 0 to 1, spread over ±10%.</param>
    public static TimeSpan Delay(int attempts, double sample)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(attempts, 1);
        if (sample is < 0 or > 1) throw new ArgumentOutOfRangeException(nameof(sample));
        var seconds = Minutes[Math.Min(attempts, Minutes.Length) - 1] * 60d;
        return TimeSpan.FromSeconds(Math.Round(seconds * (0.9 + 0.2 * sample), 3));
    }
}
