using Rystem.CommunicationServices.Domains.Administration;

namespace Rystem.CommunicationServices.Domains.Marketplace;

/// <summary>Whether an organization may use what it bought. Unsubscribed is final.</summary>
public enum SubscriptionState { Pending, Active, Suspended, Unsubscribed }

/// <summary>What an event does to the state. An activation only completes a pending purchase.</summary>
public sealed record StateChange(SubscriptionState State, bool OnlyFromPending);

public static class MarketplaceEventTypes
{
    public const string LandingSubmitted = "landing.submitted", Activated = "subscription.activated",
        PlanChanged = "subscription.plan_changed", QuantityChanged = "subscription.quantity_changed",
        Renewed = "subscription.renewed", Suspended = "subscription.suspended",
        Reinstated = "subscription.reinstated", Unsubscribed = "subscription.unsubscribed";

    public static bool IsKnown(string type) => type is LandingSubmitted or Activated or PlanChanged or QuantityChanged
        or Renewed or Suspended or Reinstated or Unsubscribed;

    public static StateChange? Change(string type) => type switch
    {
        Activated => new(SubscriptionState.Active, true),
        Suspended => new(SubscriptionState.Suspended, false),
        Reinstated => new(SubscriptionState.Active, false),
        Unsubscribed => new(SubscriptionState.Unsubscribed, false),
        _ => null
    };

    /// <summary>Events that carry the purchase and may create the organization.</summary>
    public static bool Provisions(string type) => type is LandingSubmitted or Activated;
}

public static class HubStatus
{
    /// <summary>The state the hub's status names, or null when it says nothing certain.</summary>
    public static SubscriptionState? Map(string? marketplaceStatus, string? licenseStatus)
    {
        var marketplace = marketplaceStatus?.ToLowerInvariant();
        var license = licenseStatus?.ToLowerInvariant();
        if (marketplace == "unsubscribed") return SubscriptionState.Unsubscribed;
        if (marketplace == "suspended" || marketplace == "subscribed" &&
                license is "suspended" or "decommissioning" or "decommissioned")
            return SubscriptionState.Suspended;
        return marketplace == "subscribed" && license == "active" ? SubscriptionState.Active : null;
    }
}

public static class CustomerNames
{
    private const string Fallback = "Marketplace customer";

    public static string Organization(string? tenantName, string? email)
    {
        foreach (var candidate in new[] { tenantName, email?[(email.LastIndexOf('@') + 1)..] })
        {
            var name = new string((candidate ?? "").Where(c => !char.IsControl(c)).ToArray()).Trim();
            if (name.Length > 120) name = name[..(char.IsHighSurrogate(name[119]) ? 119 : 120)].TrimEnd();
            if (Administration.Organization.IsValidName(name)) return name;
        }
        return Fallback;
    }

    /// <summary>A display name for the first account. It identifies nobody: Microsoft's object and tenant do.</summary>
    public static string Username(string? email)
    {
        var local = email?.Split('@')[0] ?? "";
        var name = new string(local.Where(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-').Take(64).ToArray());
        return Administration.Organization.IsValidUsername(name) ? name : "owner";
    }
}

public static class RetryDelays
{
    public static TimeSpan After(int attempts) =>
        TimeSpan.FromSeconds(attempts >= 9 ? 300 : Math.Min(300, 1 << Math.Max(1, attempts)));
}

/// <summary>What the platform counts and reports, and the consumption tag the hub knows it by unless configured
/// otherwise. Sent e-mail is the only one.</summary>
public static class UsageMeter
{
    public const string Email = "email", EmailTag = "email_sent";

    public static bool IsTag(string tag) =>
        tag.Length is > 0 and <= 100 && tag.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-');
}
