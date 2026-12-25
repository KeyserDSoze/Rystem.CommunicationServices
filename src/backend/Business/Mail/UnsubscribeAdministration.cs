using System.Text.Json.Serialization;
using Rystem.CommunicationServices.Business.Administration;
using Rystem.CommunicationServices.Business.Email;

namespace Rystem.CommunicationServices.Business.Mail;

/// <summary>A recipient who used a hosted link of one sender address.</summary>
public sealed record Unsubscription([property: JsonIgnore] string SenderAddress, [property: JsonIgnore] string Address,
    DateTimeOffset CreatedAt)
{
    public override string ToString() => "Unsubscription [redacted]";
}

/// <summary>The organization's list; every operation checks the actor again in the database.</summary>
public interface IUnsubscribeListStore
{
    /// <summary>Ordered by sender address, then recipient, starting after the given pair.</summary>
    Task<(DomainStatus Status, IReadOnlyList<Unsubscription> Entries)> ListAsync(MembershipActor actor,
        string? afterSender, string? afterAddress, int limit, CancellationToken ct);
    Task<DomainStatus> RemoveAsync(MembershipActor actor, string? senderAddress, string? address, CancellationToken ct);
}

/// <summary>Where hosted links point, for the platform administrator.</summary>
public interface IUnsubscribeSettingsStore
{
    Task<(bool Allowed, string? PublicBaseUrl)> ReadAsync(MembershipActor actor, CancellationToken ct);
    /// <param name="publicBaseUrl">Null removes the setting: no new hosted link can then be issued.</param>
    Task<bool> SaveAsync(MembershipActor actor, string? publicBaseUrl, CancellationToken ct);
}
