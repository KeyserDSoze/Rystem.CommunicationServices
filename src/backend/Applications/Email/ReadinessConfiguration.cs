using Rystem.CommunicationServices.Business.Email;

namespace Rystem.CommunicationServices.Applications.Email;

public static class ReadinessConfiguration
{
    public const string PublicApiBaseUrl = "Portal:PublicApiBaseUrl";

    public static SendReadinessSettings Create(IConfiguration configuration)
    {
        var combined = configuration["HostRuntime:Profile"] is null or "Combined";
        bool Off(string flag) => combined && configuration.GetValue<bool?>(flag) == false;
        return new(configuration.GetValue<bool>("EmailDkim:Enabled"),
            Off(EmailWorkerDefaults.DnsRefresh) || Off("EmailDns:RefreshDkim"), Off(EmailWorkerDefaults.Retention),
            Address(configuration[PublicApiBaseUrl]));
    }

    // Shown to administrators as the address their applications call, so it must be a plain HTTPS base.
    private static string? Address(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        if (!Uri.TryCreate(value, UriKind.Absolute, out var url) || url.Scheme != Uri.UriSchemeHttps ||
            url.UserInfo.Length != 0 || value.Contains('?') || value.Contains('#'))
            throw new InvalidOperationException($"{PublicApiBaseUrl} must be an absolute https URL without user information, query or fragment.");
        return url.AbsoluteUri.TrimEnd('/');
    }
}
