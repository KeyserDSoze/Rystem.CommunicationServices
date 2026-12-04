using Rystem.CommunicationServices.Business.Administration;

namespace Rystem.CommunicationServices.Infrastructures.Administration;

public sealed class IdentityPasswordHasher : IAdministratorPasswordHasher
{
    public string Hash(string password) => throw new NotImplementedException();
    public bool Verify(string hash, string password) => throw new NotImplementedException();
}
