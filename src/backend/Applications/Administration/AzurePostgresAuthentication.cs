using Azure.Core;
using Azure.Identity;
using Npgsql;
using System.Text.RegularExpressions;

namespace Rystem.CommunicationServices.Applications.Administration;

/// <summary>Explicit Azure public-cloud identity; no DefaultAzureCredential or static-password fallback.</summary>
public static class AzurePostgresAuthentication
{
    private static readonly TokenRequestContext Scope=new(["https://ossrdbms-aad.database.windows.net/.default"]);
    private static readonly HashSet<string> AllowedKeys=new(StringComparer.OrdinalIgnoreCase)
    {
        "Host","Port","Database","Username","Search Path","SSL Mode","Root Certificate",
        "Timeout","Command Timeout","Maximum Pool Size","Minimum Pool Size","Connection Idle Lifetime",
        "Connection Lifetime","Pooling","Application Name","Keepalive"
    };

    public static NpgsqlConnectionStringBuilder ValidateConnection(string connection)
    {
        try
        {
            var settings=new NpgsqlConnectionStringBuilder(connection);
            // ConnectionStringBuilder.Keys may include supported-but-unset keys;
            // examine only explicitly serialized canonical settings.
            var explicitSettings=new System.Data.Common.DbConnectionStringBuilder { ConnectionString=settings.ConnectionString };
            if(explicitSettings.Keys.Cast<string>().Any(key=>!AllowedKeys.Contains(key)) ||
                !Regex.IsMatch(settings.Host ?? "",@"^[a-z0-9][a-z0-9-]{0,61}[a-z0-9]\.postgres\.database\.azure\.com$",RegexOptions.IgnoreCase|RegexOptions.CultureInvariant) ||
                settings.Port!=5432 || string.IsNullOrWhiteSpace(settings.Username) ||
                string.IsNullOrWhiteSpace(settings.Database) || string.IsNullOrWhiteSpace(settings.SearchPath) ||
                settings.SslMode!=SslMode.VerifyFull)
                throw new InvalidOperationException("Invalid managed database connection configuration.");
            return settings;
        }
        catch(ArgumentException)
        {
            throw new InvalidOperationException("Invalid managed database connection configuration.");
        }
    }

    public static Guid IdentityFor(IConfiguration config,string name)
    {
        var entries=config.GetSection("DatabaseAuthentication:ManagedIdentityClientIds").GetChildren().ToArray();
        var ids=new Dictionary<string,Guid>(StringComparer.OrdinalIgnoreCase);
        var used=new HashSet<Guid>();
        foreach(var entry in entries)
        {
            if(!Guid.TryParseExact(entry.Value,"D",out var id)||id==Guid.Empty ||
                string.IsNullOrWhiteSpace(config.GetConnectionString(entry.Key)) ||
                !ids.TryAdd(entry.Key,id)||!used.Add(id))
                throw new InvalidOperationException("Managed database identities must be explicit, configured and distinct.");
        }
        if(!ids.TryGetValue(name,out var selected))
            throw new InvalidOperationException("Managed database capability identity missing.");
        return selected;
    }

    public static NpgsqlDataSource Create(IConfiguration config,string name,string connection)
    {
        var settings=ValidateConnection(connection);
        var id=IdentityFor(config,name);
        // Reject ambient alternate PostgreSQL credential/identity settings.
        foreach(var variable in new[]{"PGPASSWORD","PGPASSFILE","PGSSLCERT","PGSSLKEY","PGSSLROOTCERT","PGOPTIONS"})
            if(!string.IsNullOrEmpty(Environment.GetEnvironmentVariable(variable)))
                throw new InvalidOperationException("Ambient PostgreSQL configuration is not allowed in managed identity mode.");
        var credential=new ManagedIdentityCredential(ManagedIdentityId.FromUserAssignedClientId(id.ToString("D")));
        var builder=new NpgsqlDataSourceBuilder(settings.ConnectionString);
        builder.UsePeriodicPasswordProvider((_,ct)=>ReadTokenAsync(credential,ct),
            TimeSpan.FromMinutes(2),TimeSpan.FromSeconds(10));
        return builder.Build();
    }

    public static async ValueTask<string> ReadTokenAsync(TokenCredential credential,CancellationToken ct)
    {
        try
        {
            var token=await credential.GetTokenAsync(Scope,ct);
            if(string.IsNullOrWhiteSpace(token.Token)||token.ExpiresOn<=DateTimeOffset.UtcNow.AddSeconds(30))
                throw new InvalidOperationException("Managed database token unavailable.");
            return token.Token;
        }
        catch(OperationCanceledException) when(ct.IsCancellationRequested) { throw; }
        catch(Exception)
        {
            // Do not preserve provider exceptions that may contain identity or endpoint details.
            throw new InvalidOperationException("Managed database token unavailable.");
        }
    }
}
