namespace Rystem.CommunicationServices.Business.Email;

public interface IDomainDns
{
    Task<IReadOnlyList<string>?> ReadTxtAsync(string name, CancellationToken ct);
}
