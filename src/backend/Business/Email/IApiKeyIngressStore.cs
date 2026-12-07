namespace Rystem.CommunicationServices.Business.Email;

public interface IApiKeyIngressStore
{
    Task<bool> ReserveAsync(int bucket, CancellationToken ct);
}
