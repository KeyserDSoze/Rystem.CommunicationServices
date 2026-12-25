using Rystem.CommunicationServices.Domains.Mail;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Mail;

public sealed class MxPlanTests
{
    private static MxPlan Plan(MxLookup lookup, params (int Preference, string Host)[] records) =>
        MxPlan.Create("example.test", lookup, records, _ => 0);

    [Fact]
    public void Hosts_are_tried_in_preference_order()
    {
        var plan = Plan(MxLookup.Found, (20, "b.example.test"), (10, "a.example.test."), (30, "C.example.test"));
        Assert.Equal(MxPlanStatus.Hosts, plan.Status);
        Assert.False(plan.Implicit);
        Assert.Equal(["a.example.test", "b.example.test", "c.example.test"], plan.Hosts);
    }

    [Fact]
    public void Equal_preferences_are_chosen_at_random()
    {
        (int, string)[] records = [(10, "a.test"), (10, "b.test"), (10, "c.test"), (5, "first.test")];
        var orders = Enumerable.Range(0, 200)
            .Select(_ => string.Join(",", MxPlan.Create("example.test", MxLookup.Found, records, Random.Shared.Next).Hosts))
            .Distinct().ToArray();
        Assert.True(orders.Length > 3);
        Assert.All(orders, order => Assert.StartsWith("first.test,", order));
    }

    [Fact]
    public void Without_mx_records_the_domain_itself_is_the_host()
    {
        var plan = Plan(MxLookup.NoData);
        Assert.True(plan.Implicit);
        Assert.Equal(["example.test"], plan.Hosts);
    }

    [Fact]
    public void A_null_mx_and_a_missing_domain_are_permanent()
    {
        Assert.Equal(MxPlanStatus.NullMx, Plan(MxLookup.Found, (0, ".")).Status);
        Assert.Equal(MxPlanStatus.NullMx, Plan(MxLookup.Found, (0, "")).Status);
        Assert.Equal(MxPlanStatus.NoSuchDomain, Plan(MxLookup.NoSuchName).Status);
        // A null entry beside real hosts is not a null MX.
        Assert.Equal(["a.test"], Plan(MxLookup.Found, (0, "."), (10, "a.test")).Hosts);
    }

    [Fact]
    public void A_dns_failure_is_temporary_and_never_means_absence()
    {
        var plan = Plan(MxLookup.Unavailable);
        Assert.Equal(MxPlanStatus.Unavailable, plan.Status);
        Assert.Empty(plan.Hosts);
    }

    [Fact]
    public void Hosts_are_bounded_and_repeated_names_count_once()
    {
        var records = Enumerable.Range(1, 40).Select(i => (i, $"mx{i}.test")).Append((0, "MX1.test.")).ToArray();
        var plan = MxPlan.Create("example.test", MxLookup.Found, records, _ => 0);
        Assert.Equal(["mx1.test", "mx2.test", "mx3.test", "mx4.test", "mx5.test"], plan.Hosts);
    }
}
