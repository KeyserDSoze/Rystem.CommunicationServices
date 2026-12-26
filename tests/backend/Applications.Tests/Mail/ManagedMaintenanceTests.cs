using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Rystem.CommunicationServices.Applications.Mail;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Mail;

/// <summary>On Azure the database accepts tokens only: mail maintenance of the portal connects like every other
/// capability (007).</summary>
public sealed class ManagedMaintenanceTests
{
    private const string Azure = "Host=server.postgres.database.azure.com;Database=rystem;Username=rystem_mail_maintenance;Search Path=rystem;SSL Mode=VerifyFull";

    private sealed class Production : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Production";
        public string ApplicationName { get; set; } = "Applications";
        public string ContentRootPath { get; set; } = "";
        public IFileProvider ContentRootFileProvider { get; set; } = null!;
    }

    private static async Task<string> FailureAsync(string connection, string? identity)
    {
        var settings = new Dictionary<string, string?>
        {
            ["Mail:MaintenanceEnabled"] = "true",
            ["ConnectionStrings:PostgresMailMaintenance"] = connection,
            ["DatabaseAuthentication:Mode"] = "AzureManagedIdentity",
            ["ContentStorage:Mode"] = "Local",
            ["ContentStorage:Local:AllowInProduction"] = "true",
            ["ContentStorage:Local:Path"] = Path.GetTempPath(),
            ["ContentStorage:Encryption:ActiveKeyId"] = "k1",
            ["ContentStorage:Encryption:Keys:k1"] = Convert.ToBase64String(new byte[32])
        };
        if (identity is not null) settings["DatabaseAuthentication:ManagedIdentityClientIds:PostgresMailMaintenance"] = identity;
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        using var service = new MailMaintenanceHostedService(configuration, new Production(),
            NullLogger<MailMaintenanceHostedService>.Instance);
        var failure = await Assert.ThrowsAnyAsync<Exception>(() => service.StartAsync(CancellationToken.None));
        return failure.Message;
    }

    [Fact]
    public async Task Maintenance_takes_a_token_only_for_a_verified_Azure_connection_with_its_own_identity()
    {
        Assert.Equal("Invalid managed database connection configuration.",
            await FailureAsync(Azure.Replace("server.postgres.database.azure.com", "localhost"), "11111111-1111-4111-8111-111111111111"));
        Assert.Equal("Managed database capability identity missing.", await FailureAsync(Azure, null));
    }
}
