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
        return NpgsqlDataSource.Create(connection);
    }

    public static TenantDatabase CreateTenant(IServiceProvider services)
    {
        var config=services.GetRequiredService<IConfiguration>();
        return string.IsNullOrWhiteSpace(config.GetConnectionString("PostgresTenant"))
            ? new TenantDatabase(services.GetRequiredService<NpgsqlDataSource>(),null)
            : TenantDatabase.FromDedicatedSource(Create(services,"PostgresTenant"));
    }
}
