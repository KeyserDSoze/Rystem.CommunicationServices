using System.Globalization;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Marketplace;

/// <summary>Usage is billed by UTC day, so what the tests call "minutes ago" may not reach into yesterday.</summary>
public sealed class UsageClockTests
{
    [Theory]
    [InlineData("2026-12-28T00:00:00Z")]
    [InlineData("2026-12-28T00:12:00Z")]
    [InlineData("2026-12-28T00:30:00Z")]
    [InlineData("2026-12-28T00:31:01Z")]
    [InlineData("2026-12-28T13:00:00Z")]
    [InlineData("2026-12-28T23:59:59Z")]
    public void Half_an_hour_before_the_anchor_is_the_same_day_and_the_anchor_is_close_to_now(string at)
    {
        var now = DateTimeOffset.Parse(at, CultureInfo.InvariantCulture);

        var anchor = UsageClock.Anchor(now);

        Assert.Equal(anchor.UtcDateTime.Date, anchor.AddMinutes(-30).UtcDateTime.Date);
        Assert.InRange(now - anchor, TimeSpan.Zero, TimeSpan.FromMinutes(32));
    }
}

internal static class UsageClock
{
    /// <summary>What "minutes ago" counts from: now, or the end of yesterday while today is too young to hold the usage
    /// of a test, so that it is all of one UTC day whenever the test runs.</summary>
    public static DateTimeOffset Anchor(DateTimeOffset now) => now.UtcDateTime.TimeOfDay > TimeSpan.FromMinutes(31)
        ? now : new DateTimeOffset(now.UtcDateTime.Date, TimeSpan.Zero).AddSeconds(-1);
}
