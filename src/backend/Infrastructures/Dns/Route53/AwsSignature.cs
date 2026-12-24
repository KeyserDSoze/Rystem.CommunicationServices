using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Rystem.CommunicationServices.Infrastructures.Dns.Route53;

/// <summary>AWS Signature Version 4 for Route 53, which is signed for us-east-1. Only the host and date headers
/// are signed.</summary>
public static class AwsSignature
{
    private const string Region = "us-east-1";
    private const string Service = "route53";

    public static void Sign(HttpRequestMessage request, byte[] body, string accessKeyId, string secretAccessKey, DateTimeOffset now)
    {
        var date = now.UtcDateTime.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
        var day = date[..8];
        var uri = request.RequestUri!;
        var query = string.Join('&', uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(x => x.Split('=', 2))
            .Select(x => (Key: Encode(x[0]), Value: Encode(x.Length == 2 ? x[1] : "")))
            .OrderBy(x => x.Key, StringComparer.Ordinal).ThenBy(x => x.Value, StringComparer.Ordinal)
            .Select(x => x.Key + "=" + x.Value));
        var canonical = $"{request.Method.Method}\n{uri.AbsolutePath}\n{query}\nhost:{uri.Host}\nx-amz-date:{date}\n\n" +
            $"host;x-amz-date\n{Convert.ToHexStringLower(SHA256.HashData(body))}";
        var scope = $"{day}/{Region}/{Service}/aws4_request";
        var signed = $"AWS4-HMAC-SHA256\n{date}\n{scope}\n" +
            Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
        var key = Encoding.UTF8.GetBytes("AWS4" + secretAccessKey);
        foreach (var part in new[] { day, Region, Service, "aws4_request", signed })
        {
            var next = HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(part));
            CryptographicOperations.ZeroMemory(key);
            key = next;
        }
        request.Headers.TryAddWithoutValidation("X-Amz-Date", date);
        request.Headers.TryAddWithoutValidation("Authorization", $"AWS4-HMAC-SHA256 Credential={accessKeyId}/{scope}, " +
            $"SignedHeaders=host;x-amz-date, Signature={Convert.ToHexStringLower(key)}");
    }

    private static string Encode(string value) => Uri.EscapeDataString(Uri.UnescapeDataString(value));
}
