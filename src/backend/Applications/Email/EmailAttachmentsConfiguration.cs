using Npgsql;
using Rystem.CommunicationServices.Applications.Administration;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Infrastructures.Administration;
using Rystem.CommunicationServices.Infrastructures.Email;
using Rystem.CommunicationServices.Infrastructures.Scanning;
using Rystem.CommunicationServices.Infrastructures.Storage;

namespace Rystem.CommunicationServices.Applications.Email;

/// <summary>The attachment capability (001-FR-020): off unless a deployment turns it on. The policy of an organization
/// is administered either way.</summary>
public static class EmailAttachmentsConfiguration
{
    public const string EnabledKey = "EmailAttachments:Enabled";
    public const string LifetimeKey = "EmailAttachments:UploadLifetimeHours";
    public const string UploadConnection = "PostgresEmailUpload";

    public static bool Enabled(IConfiguration configuration) => configuration.GetValue<bool>(EnabledKey);

    /// <summary>Whether a scanner is set, without saying where it is.</summary>
    public static bool ScannerConfigured(IConfiguration configuration) =>
        !string.IsNullOrEmpty(configuration["ContentScanner:Clamd:Host"]) ||
        !string.IsNullOrEmpty(configuration["ContentScanner:Clamd:SocketPath"]);

    /// <summary>How long a staged file can be referred to.</summary>
    public static int LifetimeHours(IConfiguration configuration)
    {
        var text = configuration[LifetimeKey];
        if (string.IsNullOrEmpty(text)) return 24;
        return int.TryParse(text, out var hours) && hours is >= 1 and <= 72
            ? hours : throw new InvalidOperationException($"{LifetimeKey} is between 1 and 72.");
    }

    public static IServiceCollection AddEmailAttachments(this IServiceCollection services)
    {
        services.AddSingleton<IAttachmentPolicyStore, PostgresAttachmentPolicyStore>();
        services.AddSingleton<AttachmentPolicyService>();
        // Resolved only when the capability is on: its login and its storage are then required.
        services.AddSingleton(sp => new PostgresUploadStore(DatabaseSources.Create(sp, UploadConnection)));
        services.AddSingleton<IUploadStore>(sp => sp.GetRequiredService<PostgresUploadStore>());
        services.AddSingleton(sp =>
        {
            var configuration = sp.GetRequiredService<IConfiguration>();
            var content = ContentStorageConfiguration.Create(configuration,
                    sp.GetRequiredService<IHostEnvironment>().IsProduction())
                ?? throw new InvalidOperationException("Attachments need ContentStorage:Mode.");
            return new UploadService(sp.GetRequiredService<IUploadStore>(), content,
                ContentScannerConfiguration.Create(configuration), LifetimeHours(configuration));
        });
        services.AddSingleton(sp => new PostgresContentRetentionStore(
            DatabaseSources.Create(sp, ContentRetentionHostedService.Connection)));
        services.AddHostedService<ContentRetentionHostedService>();
        return services;
    }

    public static async Task ValidateEmailAttachmentsAsync(this IServiceProvider services, CancellationToken ct = default)
    {
        _ = services.GetRequiredService<UploadService>();
        await services.GetRequiredService<PostgresUploadStore>().ValidateAsync(
            services.GetRequiredService<NpgsqlDataSource>(), services.GetRequiredService<TenantDatabase>(), ct);
    }
}
