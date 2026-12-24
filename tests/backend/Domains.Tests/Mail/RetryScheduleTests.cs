using Rystem.CommunicationServices.Domains.Mail;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Mail;

public sealed class RetryScheduleTests
{
    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 5)]
    [InlineData(3, 15)]
    [InlineData(4, 30)]
    [InlineData(5, 60)]
    [InlineData(6, 120)]
    [InlineData(7, 240)]
    [InlineData(8, 240)]
    [InlineData(500, 240)]
    public void Temporary_failures_follow_the_schedule(int attempts, int minutes) =>
        Assert.Equal(TimeSpan.FromMinutes(minutes), RetrySchedule.Delay(attempts, 0.5));

    [Theory]
    [InlineData(0.0, 54)]
    [InlineData(0.5, 60)]
    [InlineData(1.0, 66)]
    public void Jitter_stays_within_ten_percent(double sample, int seconds) =>
        Assert.Equal(TimeSpan.FromSeconds(seconds), RetrySchedule.Delay(1, sample));

    [Theory]
    [InlineData(0, 0.5)]
    [InlineData(1, -0.1)]
    [InlineData(1, 1.1)]
    public void Invalid_input_is_refused(int attempts, double sample) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => RetrySchedule.Delay(attempts, sample));

    [Fact]
    public void The_schedule_fills_the_longest_window_with_a_bounded_number_of_attempts()
    {
        var elapsed = TimeSpan.Zero;
        var attempts = 0;
        while (elapsed < TransportRules.MaximumRetryWindow) elapsed += RetrySchedule.Delay(++attempts, 0.5);
        Assert.InRange(attempts, 30, 40);
    }
}
