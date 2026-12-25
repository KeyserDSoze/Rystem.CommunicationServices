using Rystem.CommunicationServices.Domains.Mail;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Mail;

public sealed class WarmupScheduleTests
{
    [Theory]
    [InlineData(1, 50)]
    [InlineData(2, 100)]
    [InlineData(3, 200)]
    [InlineData(4, 400)]
    [InlineData(5, 600)]
    [InlineData(6, 1000)]
    [InlineData(7, 1500)]
    [InlineData(8, 3000)]
    [InlineData(14, 3000)]
    [InlineData(15, 10000)]
    [InlineData(22, 25000)]
    [InlineData(29, 50000)]
    [InlineData(35, 50000)]
    public void The_default_grows_daily_for_a_week_then_weekly(int day, int cap) =>
        Assert.Equal(cap, WarmupSchedule.Default.CapFor(day));

    [Fact]
    public void After_five_weeks_there_is_no_cap() => Assert.Null(WarmupSchedule.Default.CapFor(36));

    [Fact]
    public void The_first_day_is_the_day_the_address_started()
    {
        var started = new DateOnly(2026, 12, 25);
        Assert.Equal(1, WarmupSchedule.Day(started, started));
        Assert.Equal(8, WarmupSchedule.Day(started, started.AddDays(7)));
        // A clock behind the start date must not lift the cap.
        Assert.Equal(1, WarmupSchedule.Day(started, started.AddDays(-3)));
    }

    [Fact]
    public void A_configured_schedule_has_up_to_eleven_positive_steps()
    {
        var schedule = WarmupSchedule.TryCreate([10, 20]);
        Assert.NotNull(schedule);
        Assert.Equal(20, schedule.CapFor(2));
        Assert.Null(schedule.CapFor(3));
        Assert.Null(WarmupSchedule.TryCreate(null));
        Assert.Null(WarmupSchedule.TryCreate([]));
        Assert.Null(WarmupSchedule.TryCreate([1, 0]));
        Assert.Null(WarmupSchedule.TryCreate(Enumerable.Repeat(1, 12).ToArray()));
    }
}
