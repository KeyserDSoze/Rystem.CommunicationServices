using Npgsql;
using Rystem.CommunicationServices.Applications.Administration;

namespace Rystem.CommunicationServices.MailHost.Hosting;

/// <summary>Database connections of the mail host roles: the password of the connection string, or a token of the
/// capability's own user-assigned identity (007). One bounded pool per capability.</summary>
public static class MailDatabase
{
    public static bool Managed(IConfiguration configuration) => configuration["DatabaseAuthentication:Mode"] switch
    {
        null or "Password" => false,
        "AzureManagedIdentity" => true,
        _ => throw new InvalidOperationException("Unsupported database authentication mode.")
    };

    public static NpgsqlDataSource Create(IConfiguration configuration, string name, string connection)
    {
        connection = DatabasePools.Bounded(configuration, name, connection);
        return Managed(configuration) ? AzurePostgresAuthentication.Create(configuration, name, connection)
            : NpgsqlDataSource.Create(connection);
    }
}
