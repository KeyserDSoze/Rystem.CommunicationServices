using System.Text.Json;
using Rystem.CommunicationServices.Business.Administration;
using Rystem.CommunicationServices.Infrastructures.Administration;

namespace Rystem.CommunicationServices.Applications.Administration;

/// <summary>The --reset-administrator command: one account, settings from configuration, no listener.</summary>
public static class AdministratorRecoveryCommand
{
    public const string Argument = "--reset-administrator";

    public static async Task<bool> RunAsync(IServiceProvider services, IConfiguration configuration, CancellationToken ct)
    {
        var organization = configuration["Administration:Recovery:TenantId"];
        Guid? tenantId = null;
        if (!string.IsNullOrEmpty(organization))
        {
            if (!Guid.TryParse(organization, out var parsed)) return false;
            tenantId = parsed;
        }
        var recovery = new AdministratorRecoveryService(services.GetRequiredService<PostgresAdministratorStore>(),
            services.GetRequiredService<IAdministratorPasswordHasher>());
        var recovered = await recovery.RecoverAsync(tenantId, configuration["Administration:Recovery:Username"],
            configuration["Administration:Recovery:TemporaryPassword"], ct);
        if (recovered is null) return false;
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            recovered = true, tenantId = recovered.TenantId, administratorId = recovered.Id
        }));
        return true;
    }
}
