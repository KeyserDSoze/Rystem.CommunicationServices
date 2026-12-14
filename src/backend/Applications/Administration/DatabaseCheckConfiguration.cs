namespace Rystem.CommunicationServices.Applications.Administration;

/// <summary>Restricted acceptance topology; validates configuration without connecting.</summary>
public static class DatabaseCheckConfiguration
{
    public static void Validate(IConfiguration config)
    {
        if(config["DatabaseAuthentication:Mode"]!="AzureManagedIdentity" ||
            !config.GetSection("ConnectionStrings").GetChildren().Select(x=>x.Key)
                .ToHashSet(StringComparer.Ordinal).SetEquals(["Postgres","PostgresTenant"]) ||
            !config.GetSection("DatabaseAuthentication:ManagedIdentityClientIds").GetChildren().Select(x=>x.Key)
                .ToHashSet(StringComparer.Ordinal).SetEquals(["Postgres","PostgresTenant"]))
            throw new InvalidOperationException("Database acceptance requires exactly two explicit managed capability connections.");

        var auth=AzurePostgresAuthentication.ValidateConnection(config.GetConnectionString("Postgres")!);
        var tenant=AzurePostgresAuthentication.ValidateConnection(config.GetConnectionString("PostgresTenant")!);
        if(auth.Host!=tenant.Host || auth.Database!="rystem" || tenant.Database!="rystem" ||
            auth.SearchPath!="rystem" || tenant.SearchPath!="rystem" ||
            auth.Username!="rystem_auth" || tenant.Username!="rystem_tenant" ||
            AzurePostgresAuthentication.IdentityFor(config,"Postgres")==
            AzurePostgresAuthentication.IdentityFor(config,"PostgresTenant"))
            throw new InvalidOperationException("Database acceptance requires distinct restricted roles in one reviewed database.");
    }
}
