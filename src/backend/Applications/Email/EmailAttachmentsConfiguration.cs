using Microsoft.Extensions.DependencyInjection;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Infrastructures.Email;

namespace Rystem.CommunicationServices.Applications.Email;

/// <summary>The attachment capability (001-FR-020): off unless a deployment turns it on. The policy of an organization
/// is administered either way.</summary>
public static class EmailAttachmentsConfiguration
{
    public const string EnabledKey = "EmailAttachments:Enabled";

    public static bool Enabled(IConfiguration configuration) => configuration.GetValue<bool>(EnabledKey);

    /// <summary>Whether a scanner is set, without saying where it is.</summary>
    public static bool ScannerConfigured(IConfiguration configuration) =>
        !string.IsNullOrEmpty(configuration["ContentScanner:Clamd:Host"]) ||
        !string.IsNullOrEmpty(configuration["ContentScanner:Clamd:SocketPath"]);

    public static IServiceCollection AddEmailAttachments(this IServiceCollection services)
    {
        services.AddSingleton<IAttachmentPolicyStore, PostgresAttachmentPolicyStore>();
        services.AddSingleton<AttachmentPolicyService>();
        return services;
    }
}
