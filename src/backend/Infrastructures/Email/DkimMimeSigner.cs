using Rystem.CommunicationServices.Domains.Email;

namespace Rystem.CommunicationServices.Infrastructures.Email;

public sealed class DkimMimeSigner(DkimKeyProtector protector)
{
    public byte[] Sign(byte[] mime, DkimProtectedKey key, DkimKeyIdentity expectedIdentity, string expectedFrom)
    {
        _ = protector;
        throw new NotImplementedException();
    }
}
