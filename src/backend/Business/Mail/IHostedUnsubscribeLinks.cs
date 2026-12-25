namespace Rystem.CommunicationServices.Business.Mail;

public interface IHostedUnsubscribeLinks
{
    /// <summary>A link with a new token. Nothing is stored until the message that carries it is accepted.</summary>
    /// <returns>Null while the platform has no public address for links.</returns>
    Task<string?> CreateAsync(CancellationToken ct);
}
