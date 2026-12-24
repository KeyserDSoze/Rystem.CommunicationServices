using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Rystem.CommunicationServices.Infrastructures.Dns.GoogleCloudDns;

/// <summary>What signing in as a service account needs, taken from its key file. Every address in the file is
/// dropped: the platform signs in at Google's token endpoint only.</summary>
public sealed partial class GoogleServiceAccount
{
    private const int MaximumFileLength = 16 * 1024;
    private static readonly JsonSerializerOptions Stored = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private GoogleServiceAccount(string email, string keyId, string privateKey) => (Email, KeyId, PrivateKey) = (email, keyId, privateKey);

    public string Email { get; }
    public string KeyId { get; }
    internal string PrivateKey { get; }
    public override string ToString() => "GoogleServiceAccount [redacted]";

    [GeneratedRegex(@"\A[a-z0-9._-]{1,100}@[a-z0-9.-]{1,100}\.gserviceaccount\.com\z")]
    private static partial Regex ServiceEmail();

    [GeneratedRegex(@"\A[A-Za-z0-9]{1,64}\z")]
    private static partial Regex Identifier();

    /// <returns>Null unless the text is a service account key with an RSA key of 2048 to 4096 bits.</returns>
    public static GoogleServiceAccount? FromKeyFile(string? file) => Read(file, true);

    public static GoogleServiceAccount? FromSecret(string secret) => Read(secret, false);

    public string ToSecret() => JsonSerializer.Serialize(new Dictionary<string, string>
        { ["client_email"] = Email, ["private_key_id"] = KeyId, ["private_key"] = PrivateKey }, Stored);

    private static GoogleServiceAccount? Read(string? text, bool keyFile)
    {
        if (text is null || text.Length > MaximumFileLength) return null;
        try
        {
            using var document = JsonDocument.Parse(text);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || keyFile && Text(root, "type") != "service_account" ||
                Text(root, "client_email") is not { } email || !ServiceEmail().IsMatch(email) ||
                Text(root, "private_key_id") is not { } keyId || !Identifier().IsMatch(keyId) ||
                Text(root, "private_key") is not { } pem) return null;
            using var rsa = RSA.Create();
            rsa.ImportFromPem(pem);
            return rsa.KeySize is >= 2048 and <= 4096 ? new(email, keyId, rsa.ExportPkcs8PrivateKeyPem()) : null;
        }
        catch (Exception failure) when (failure is JsonException or ArgumentException or CryptographicException) { return null; }
    }

    private static string? Text(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    /// <summary>The signed assertion of the OAuth 2.0 JWT bearer flow.</summary>
    internal string Assertion(string audience, string scope, DateTimeOffset now)
    {
        var signed = Encode(JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, string>
            { ["alg"] = "RS256", ["typ"] = "JWT", ["kid"] = KeyId })) + "." +
            Encode(JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object>
            {
                ["iss"] = Email, ["scope"] = scope, ["aud"] = audience,
                ["iat"] = now.ToUnixTimeSeconds(), ["exp"] = now.ToUnixTimeSeconds() + 600
            }));
        using var rsa = RSA.Create();
        rsa.ImportFromPem(PrivateKey);
        return signed + "." + Encode(rsa.SignData(Encoding.ASCII.GetBytes(signed), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
    }

    private static string Encode(byte[] value) => Convert.ToBase64String(value).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
