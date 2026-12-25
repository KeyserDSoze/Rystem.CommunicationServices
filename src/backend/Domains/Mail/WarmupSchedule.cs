namespace Rystem.CommunicationServices.Domains.Mail;

/// <summary>How many messages a new sending address may send each day (002-FR-029): one step for each of the first
/// seven days, then one for each of the following weeks. Past the last step there is no cap.</summary>
public sealed class WarmupSchedule
{
    public const int MaximumSteps = 11;
    private const int Daily = 7;

    private WarmupSchedule(IReadOnlyList<int> caps) => Caps = caps;

    public IReadOnlyList<int> Caps { get; }

    public static WarmupSchedule Default { get; } =
        new([50, 100, 200, 400, 600, 1000, 1500, 3000, 10000, 25000, 50000]);

    /// <param name="day">The day of the warm-up, from 1.</param>
    public int? CapFor(int day)
    {
        var step = day <= Daily ? Math.Max(day, 1) - 1 : Daily + (day - Daily - 1) / 7;
        return step < Caps.Count ? Caps[step] : null;
    }

    public static int Day(DateOnly started, DateOnly today) => Math.Max(1, today.DayNumber - started.DayNumber + 1);

    public static WarmupSchedule? TryCreate(IReadOnlyList<int>? caps) =>
        caps is { Count: > 0 and <= MaximumSteps } && caps.All(x => x > 0) ? new(caps.ToArray()) : null;
}
