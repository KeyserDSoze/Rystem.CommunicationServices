using Rystem.CommunicationServices.Domains.Mail;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Mail;

/// <summary>When a refused webhook is sent again (003-FR-013).</summary>
public sealed class WebhookRetryScheduleTests
{
    private static readonly TimeSpan[] Base =
    [
        TimeSpan.FromSeconds(5), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(30), TimeSpan.FromHours(2), TimeSpan.FromHours(5),
        TimeSpan.FromHours(10), TimeSpan.FromHours(14), TimeSpan.FromHours(20), TimeSpan.FromHours(24)
    ];

    [Fact]
    public void Ten_attempts_over_about_75_hours()
    {
        Assert.Equal(10, WebhookRetrySchedule.MaximumAttempts);
        for (var attempts = 1; attempts <= 9; attempts++)
            Assert.Equal(Base[attempts - 1], WebhookRetrySchedule.Delay(attempts, 0));
        Assert.Null(WebhookRetrySchedule.Delay(10, 0));
        Assert.Null(WebhookRetrySchedule.Delay(11, 0));
        Assert.InRange(Base.Aggregate(TimeSpan.Zero, (sum, delay) => sum + delay).TotalHours, 75.5, 75.7);
        Assert.Throws<ArgumentOutOfRangeException>(() => WebhookRetrySchedule.Delay(0, 0));
    }

    [Fact]
    public void Up_to_ten_percent_is_added()
    {
        Assert.Equal(TimeSpan.FromMinutes(5.5), WebhookRetrySchedule.Delay(2, 1));
        Assert.Equal(TimeSpan.FromMinutes(5.25), WebhookRetrySchedule.Delay(2, 0.5));
        Assert.Throws<ArgumentOutOfRangeException>(() => WebhookRetrySchedule.Delay(2, -0.1));
        Assert.Throws<ArgumentOutOfRangeException>(() => WebhookRetrySchedule.Delay(2, 1.1));
    }

    [Fact]
    public void A_receiver_may_ask_to_wait_longer_up_to_a_day_and_never_less()
    {
        Assert.Equal(TimeSpan.FromHours(1), WebhookRetrySchedule.Delay(1, 0, TimeSpan.FromHours(1)));
        Assert.Equal(TimeSpan.FromMinutes(5), WebhookRetrySchedule.Delay(2, 0, TimeSpan.FromSeconds(1)));
        Assert.Equal(TimeSpan.FromHours(24), WebhookRetrySchedule.Delay(2, 0, TimeSpan.FromDays(30)));
        // The last delay with its added part is already longer than a day.
        Assert.Equal(TimeSpan.FromHours(26.4), WebhookRetrySchedule.Delay(9, 1, TimeSpan.FromDays(30)));
        // Nothing gives an attempt back once all were made.
        Assert.Null(WebhookRetrySchedule.Delay(10, 0, TimeSpan.FromHours(1)));
    }
}
