namespace Rystem.CommunicationServices.Domains.Mail;

public enum RecipientState { Pending, Accepted, Deferred, Rejected, Expired, Failed, Uncertain }

/// <summary>The rules the delivery functions apply in SQL; a change here needs the same change there.</summary>
public static class DeliveryOutcomes
{
    /// <returns>Null while any recipient still waits for a result.</returns>
    public static RecipientState? Unit(IReadOnlyCollection<RecipientState> recipients)
    {
        if (recipients.Any(x => x is RecipientState.Pending or RecipientState.Deferred)) return null;
        if (recipients.Contains(RecipientState.Uncertain)) return RecipientState.Uncertain;
        if (recipients.Contains(RecipientState.Accepted)) return RecipientState.Accepted;
        if (recipients.Contains(RecipientState.Failed)) return RecipientState.Failed;
        return recipients.Contains(RecipientState.Expired) ? RecipientState.Expired : RecipientState.Rejected;
    }

    /// <summary>The status of a message from the states of its units (002-FR-015).</summary>
    public static string Message(IReadOnlyCollection<string> units) =>
        units.Contains("handing_off") ? "handing_off"
        : units.Contains("leased") ? "leased"
        : units.Contains("pending") ? "pending"
        : units.Contains("uncertain") ? "uncertain"
        : units.Contains("accepted") ? "sent"
        : "failed";
}
