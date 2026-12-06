using System.Security.Cryptography;
using System.Text.Json.Serialization;
using Rystem.CommunicationServices.Domains.Email;

namespace Rystem.CommunicationServices.Infrastructures.Email;

public sealed class DkimProtectedKey(DkimPublicKey publicKey, string wrappingKeyId, byte[] envelope)
{
    public DkimPublicKey PublicKey { get; } = publicKey;
    public string WrappingKeyId { get; } = wrappingKeyId;
    [JsonIgnore]
    public byte[] Envelope { get; } = envelope;
}

public sealed class DkimKeyProtector : IDisposable
{
    public DkimKeyProtector(string wrappingKeyId, byte[] wrappingKey) { }
    public DkimProtectedKey Generate(DkimKeyIdentity identity) => throw new NotImplementedException();
    public RSA Open(DkimProtectedKey key, DkimKeyIdentity expectedIdentity) => throw new NotImplementedException();
    public void Dispose() { }
}
