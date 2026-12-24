using Rystem.CommunicationServices.Business.Mail.Dns;
using Rystem.CommunicationServices.Domains.Mail.Dns;

namespace Rystem.CommunicationServices.Applications.Email;

public static class DnsProvisioningConfiguration
{
    public const string SpfInclude = "MailPlatform:SpfInclude";

    public static DnsRecordsSettings Create(IConfiguration configuration)
    {
        var value = configuration[SpfInclude];
        var include = string.IsNullOrWhiteSpace(value) ? null : SpfRecord.IncludeHost(value) ??
            throw new InvalidOperationException($"{SpfInclude} must be one host name, such as spf.example.net.");
        return new(new(include), configuration.GetValue<bool>("EmailDkim:Enabled"),
            configuration.GetValue<bool>("EmailDns:RequireAuthenticatedData"));
    }
}
