using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Rystem.CommunicationServices.Domains.Mail.Dns;

namespace Rystem.CommunicationServices.Business.Mail.Dns;

/// <summary>What the zone held at one name and type, including whether an alias is in the way.</summary>
internal static class DnsFingerprint
{
    public static string Of(IReadOnlyList<DnsRecordSet> sets, string name, DnsRecordType type)
    {
        var set = sets.FirstOrDefault(x => x.Key == new DnsRecordKey(name, type));
        var alias = sets.Any(x => x.Key == new DnsRecordKey(name, DnsRecordType.Cname));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new object?[]
        {
            alias, set?.Unmanaged, set?.Values.Order(StringComparer.Ordinal).ToArray()
        }))));
    }
}
