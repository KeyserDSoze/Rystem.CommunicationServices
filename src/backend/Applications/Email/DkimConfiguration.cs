using System.Security.Cryptography;
using Rystem.CommunicationServices.Infrastructures.Email;

namespace Rystem.CommunicationServices.Applications.Email;

public static class DkimConfiguration
{
    public static DkimKeyProtector Create(IConfiguration config)
    {
        var id = config["EmailDkim:WrappingKeyId"];
        var value = config["EmailDkim:WrappingKeyBase64"];
        if (string.IsNullOrEmpty(id) || value is null || value.Length != 44)
            throw new InvalidOperationException("DKIM requires an explicitly configured wrapping key and identifier.");
        byte[]? key = null;
        try
        {
            key = Convert.FromBase64String(value);
            return new DkimKeyProtector(id, key);
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException)
        {
            throw new InvalidOperationException("Invalid DKIM wrapping key configuration.");
        }
        finally { if (key is not null) CryptographicOperations.ZeroMemory(key); }
    }
}
