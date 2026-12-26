using Npgsql;
using Rystem.CommunicationServices.Infrastructures.Administration;

namespace Rystem.CommunicationServices.Applications.Administration;

/// <summary>One dedicated pool per capability; callers own the returned pool.</summary>
public static class DatabaseSources
{
    public static NpgsqlDataSource Create(IServiceProvider services,string name)
    {
        var config=services.GetRequiredService<IConfiguration>();
        var connection=config.GetConnectionString(name);
        if(string.IsNullOrWhiteSpace(connection))
            throw new InvalidOperationException("Required database capability is missing.");
        connection=DatabasePools.Bounded(config,name,connection);
        return config["DatabaseAuthentication:Mode"] switch
        {
            null or "Password" => NpgsqlDataSource.Create(connection),
            "AzureManagedIdentity" => AzurePostgresAuthentication.Create(config,name,connection),
            _ => throw new InvalidOperationException("Unsupported database authentication mode.")
        };
    }

    public static TenantDatabase CreateTenant(IServiceProvider services)
    {
        var config=services.GetRequiredService<IConfiguration>();
        if(!string.IsNullOrWhiteSpace(config.GetConnectionString("PostgresTenant")))
            return TenantDatabase.FromDedicatedSource(Create(services,"PostgresTenant"));
        if(config["DatabaseAuthentication:Mode"]=="AzureManagedIdentity")
            throw new InvalidOperationException("Managed identity requires a dedicated tenant database capability.");
        return new TenantDatabase(services.GetRequiredService<NpgsqlDataSource>(),null);
    }
}
