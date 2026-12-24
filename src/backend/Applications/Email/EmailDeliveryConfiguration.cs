using System.Security.Cryptography;
using Rystem.CommunicationServices.Business.Mail;
using Rystem.CommunicationServices.Infrastructures.Mail;

namespace Rystem.CommunicationServices.Applications.Email;

/// <summary>Deployment settings of relay delivery (002).</summary>
public static class EmailDeliveryConfiguration
{
    public const string CredentialKeyId = "EmailDelivery:CredentialKeyId";
    public const string CredentialKey = "EmailDelivery:CredentialKey";

    /// <returns>Null when no key is configured: relay passwords can then be neither saved nor used.</returns>
    public static TransportCredentialProtector? CreateProtector(IConfiguration config)
    {
        var id = config[CredentialKeyId];
        var value = config[CredentialKey];
        if (string.IsNullOrEmpty(id) && string.IsNullOrEmpty(value)) return null;
        if (string.IsNullOrEmpty(id) || value is null || value.Length != 44)
            throw new InvalidOperationException("Relay credentials require both a 256-bit key and its identifier.");
        if (value == config["EmailDkim:WrappingKeyBase64"])
            throw new InvalidOperationException("The relay credential key must differ from the DKIM wrapping key.");
        byte[]? key = null;
        try
        {
            key = Convert.FromBase64String(value);
            return new TransportCredentialProtector(id, key);
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException)
        {
            throw new InvalidOperationException("Invalid relay credential key configuration.");
        }
        finally { if (key is not null) CryptographicOperations.ZeroMemory(key); }
    }

    /// <summary>The platform relay may be internal only when the operator says so. Lab destinations are for tests
    /// and local development, and also lift the tenant port list.</summary>
    public static RelayDestinationRules Destinations(IConfiguration config, IHostEnvironment environment)
    {
        var lab = config.GetValue<bool>("EmailDelivery:LabAllowPrivateDestinations");
        if (lab && !environment.IsDevelopment() && !environment.IsEnvironment("Testing"))
            throw new InvalidOperationException("Lab relay destinations cannot be enabled in production.");
        return new(lab, lab || config.GetValue<bool>("EmailDelivery:AllowPrivatePlatformRelay"));
    }
}
