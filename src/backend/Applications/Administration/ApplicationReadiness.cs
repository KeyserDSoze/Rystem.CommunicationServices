using Npgsql;
using Rystem.CommunicationServices.Business.Mail.Users;
using Rystem.CommunicationServices.Infrastructures.Administration;

namespace Rystem.CommunicationServices.Applications.Administration;

/// <summary>Limited runtime database readiness, not a delivery or dependency-wide guarantee.</summary>
public static class ApplicationReadiness
{
    public static async Task<IResult> CheckAsync(HttpContext http,CancellationToken ct)
    {
        http.Response.Headers.CacheControl="no-store";
        if(!http.RequestServices.GetRequiredService<IConfiguration>().GetValue("Administration:Enabled",true))
            return Unavailable();
        return await CheckDatabaseAsync(http,ct);
    }

    // Only the explicit DatabaseCheck host maps this method directly, after
    // the same startup role guard as the full service.
    public static async Task<IResult> CheckDatabaseAsync(HttpContext http,CancellationToken ct)
    {
        http.Response.Headers.CacheControl="no-store";
        if(Stopping(http)) return Unavailable();
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            var source=http.RequestServices.GetRequiredService<NpgsqlDataSource>();
            await using var command=source.CreateCommand("SELECT rystem_schema_version()");
            command.CommandTimeout=2;
            if(await command.ExecuteScalarAsync(deadline.Token) is int version &&
                version==PostgresAdministratorStore.SchemaVersion)
                return Results.Ok(new {ready=true});
        }
        catch(OperationCanceledException) when(ct.IsCancellationRequested) { throw; }
        catch(Exception)
        {
            // No SQL errors, role names, connection strings or dependency details
            // in the public probe. Startup guards still validate actual privileges.
        }
        return Unavailable();
    }

    /// <summary>The public mail settings process reaches the database with its own role.</summary>
    public static async Task<IResult> CheckMailUserAsync(HttpContext http,CancellationToken ct)
    {
        http.Response.Headers.CacheControl="no-store";
        if(Stopping(http)) return Unavailable();
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            await http.RequestServices.GetRequiredService<IMailUserStore>().DiscoveryAsync("ready.invalid",deadline.Token);
            return Results.Ok(new {ready=true});
        }
        catch(OperationCanceledException) when(ct.IsCancellationRequested) { throw; }
        catch(Exception) { return Unavailable(); }
    }

    // A replica that is being removed takes no new work.
    private static bool Stopping(HttpContext http)=>
        http.RequestServices.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping.IsCancellationRequested;

    private static IResult Unavailable()=>Results.Json(new {ready=false},statusCode:StatusCodes.Status503ServiceUnavailable);
}
