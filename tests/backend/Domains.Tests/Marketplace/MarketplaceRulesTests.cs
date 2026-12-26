using Rystem.CommunicationServices.Domains.Marketplace;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Marketplace;

/// <summary>What events and the hub's status mean, and what a new organization is called (013-AC-05, 08, 09).</summary>
public sealed class MarketplaceRulesTests
{
    [Theory]
    [InlineData("subscription.activated", SubscriptionState.Active, true)]
    [InlineData("subscription.suspended", SubscriptionState.Suspended, false)]
    [InlineData("subscription.reinstated", SubscriptionState.Active, false)]
    [InlineData("subscription.unsubscribed", SubscriptionState.Unsubscribed, false)]
    public void An_event_changes_the_state(string type, SubscriptionState state, bool onlyFromPending)
    {
        Assert.Equal(new StateChange(state, onlyFromPending), MarketplaceEventTypes.Change(type));
        Assert.True(MarketplaceEventTypes.IsKnown(type));
    }

    [Theory]
    [InlineData("landing.submitted")]
    [InlineData("subscription.plan_changed")]
    [InlineData("subscription.quantity_changed")]
    [InlineData("subscription.renewed")]
    public void Other_known_events_change_no_state(string type)
    {
        Assert.Null(MarketplaceEventTypes.Change(type));
        Assert.True(MarketplaceEventTypes.IsKnown(type));
    }

    [Fact]
    public void Only_the_purchase_events_create_organizations()
    {
        Assert.True(MarketplaceEventTypes.Provisions("landing.submitted"));
        Assert.True(MarketplaceEventTypes.Provisions("subscription.activated"));
        Assert.False(MarketplaceEventTypes.Provisions("subscription.renewed"));
        Assert.False(MarketplaceEventTypes.IsKnown("webhook.test"));
        Assert.False(MarketplaceEventTypes.IsKnown("subscription.other"));
    }

    [Theory]
    [InlineData("Unsubscribed", "active", SubscriptionState.Unsubscribed)]
    [InlineData("Suspended", "active", SubscriptionState.Suspended)]
    [InlineData("Subscribed", "suspended", SubscriptionState.Suspended)]
    [InlineData("Subscribed", "decommissioning", SubscriptionState.Suspended)]
    [InlineData("Subscribed", "decommissioned", SubscriptionState.Suspended)]
    [InlineData("Subscribed", "active", SubscriptionState.Active)]
    [InlineData("subscribed", "ACTIVE", SubscriptionState.Active)]
    public void The_hub_status_names_a_state(string marketplace, string license, SubscriptionState expected) =>
        Assert.Equal(expected, HubStatus.Map(marketplace, license));

    [Theory]
    [InlineData("PendingFulfillmentStart", "inactive")]
    [InlineData("Subscribed", "inactive")]
    [InlineData("Subscribed", "unknown")]
    [InlineData(null, "active")]
    [InlineData("Other", null)]
    public void An_unclear_status_keeps_the_state(string? marketplace, string? license) =>
        Assert.Null(HubStatus.Map(marketplace, license));

    [Theory]
    [InlineData("Contoso S.p.A.", "a@contoso.test", "Contoso S.p.A.")]
    [InlineData("  Contoso  ", null, "Contoso")]
    [InlineData(null, "a@contoso.test", "contoso.test")]
    [InlineData("\u0007", null, "Marketplace customer")]
    public void The_organization_is_named_after_the_customer(string? tenantName, string? email, string expected) =>
        Assert.Equal(expected, CustomerNames.Organization(tenantName, email));

    [Fact]
    public void A_long_customer_name_is_cut_to_the_limit() =>
        Assert.Equal(120, CustomerNames.Organization(new string('a', 300), null).Length);

    [Theory]
    [InlineData("Jane.Doe@contoso.test", "Jane.Doe")]
    [InlineData("j+x y@contoso.test", "jxy")]
    [InlineData("é@contoso.test", "owner")]
    [InlineData(null, "owner")]
    public void The_first_account_is_named_after_the_mail_name(string? email, string expected) =>
        Assert.Equal(expected, CustomerNames.Username(email));

    [Fact]
    public void Retries_grow_and_stay_bounded()
    {
        Assert.Equal(TimeSpan.FromSeconds(2), RetryDelays.After(1));
        Assert.Equal(TimeSpan.FromSeconds(4), RetryDelays.After(2));
        Assert.Equal(TimeSpan.FromMinutes(5), RetryDelays.After(20));
        Assert.Equal(TimeSpan.FromMinutes(5), RetryDelays.After(int.MaxValue));
    }
}
