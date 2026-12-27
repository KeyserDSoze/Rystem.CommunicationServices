using Npgsql;
using Rystem.CommunicationServices.Domains.Email;
using Xunit;

namespace Rystem.CommunicationServices.Tests;

/// <summary>Writes what a test needs before an upgrade: the stores follow the current schema only.</summary>
internal static class OlderSchema
{
    /// <summary>An API key for one sender, issued by the database function every schema since 22 has.</summary>
    public static async Task<NewApiKey> IssueKeyAsync(NpgsqlConnection db, Guid tenant, Guid administrator, Guid sender)
    {
        var key = ApiKeyCredential.Generate();
        await using var command = new NpgsqlCommand("""
            SELECT set_config('rystem.tenant_id', @tenant::text, false);
            SELECT rystem_api_key_issue(@tenant,@administrator,0,@id,'Upgrade',@digest,30,ARRAY[@sender],ARRAY[]::uuid[]);
            SELECT set_config('rystem.tenant_id', '', false)
            """, db);
        command.Parameters.AddWithValue("tenant", tenant);
        command.Parameters.AddWithValue("administrator", administrator);
        command.Parameters.AddWithValue("id", key.Id);
        command.Parameters.AddWithValue("digest", key.CopyDigest());
        command.Parameters.AddWithValue("sender", sender);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.NextResultAsync() && await reader.ReadAsync());
        Assert.False(reader.IsDBNull(0), "The database refused the key.");
        return key;
    }
}
