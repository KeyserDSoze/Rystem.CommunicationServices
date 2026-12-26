using Npgsql;
using Rystem.CommunicationServices.Business.Mail.Authentication;
using Rystem.CommunicationServices.Domains.Mail.Authentication;

namespace Rystem.CommunicationServices.Infrastructures.Mail;

/// <summary>PostgresMailAuth: functions only, no table (009-FR-031).</summary>
public sealed class PostgresMailCredentialStore(NpgsqlDataSource source) : IMailCredentialStore, IAsyncDisposable
{
    public PostgresMailCredentialStore(string connectionString) : this(NpgsqlDataSource.Create(connectionString)) { }

    public Task ValidateAsync(CancellationToken ct) => PostgresMailRoleGuard.ValidateAuthAsync(source, ct);

    public async Task<bool> ReserveAsync(ThrottleKeys keys, CancellationToken ct)
    {
        await using var command = source.CreateCommand("SELECT rystem_mail_auth_reserve($1, $2, $3)");
        Add(command, keys.Pair, keys.Source, keys.Account);
        return await command.ExecuteScalarAsync(ct) is true;
    }

    public async Task<MailCredential?> FindAsync(string address, string selector, CancellationToken ct)
    {
        await using var command = source.CreateCommand("SELECT * FROM rystem_mail_auth_lookup($1, $2)");
        Add(command, address, selector);
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct)
            ? new(reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2), reader.GetFieldValue<byte[]>(3), reader.GetInt32(4),
                reader.GetFieldValue<byte[]>(5), (MailScopes)reader.GetInt16(6))
            : null;
    }

    public async Task SucceededAsync(ThrottleKeys keys, Guid tenantId, Guid credentialId, string protocol, CancellationToken ct)
    {
        await using var command = source.CreateCommand("SELECT rystem_mail_auth_succeeded($1, $2, $3, $4, $5, $6)");
        Add(command, keys.Pair, keys.Source, keys.Account, tenantId, credentialId, protocol);
        await command.ExecuteNonQueryAsync(ct);
    }

    public async Task RefundAsync(ThrottleKeys keys, CancellationToken ct)
    {
        await using var command = source.CreateCommand("SELECT rystem_mail_auth_refund($1, $2, $3)");
        Add(command, keys.Pair, keys.Source, keys.Account);
        await command.ExecuteNonQueryAsync(ct);
    }

    public async Task<IReadOnlyList<TokenProvider>> ProvidersAsync(string domain, CancellationToken ct) =>
        (await PostgresTokenDirectory.ProvidersAsync(source, domain, ct)).Select(x => x.Rules).ToArray();

    public async Task<MailTokenLink?> FindLinkAsync(string address, Guid providerId, string subject, CancellationToken ct)
    {
        await using var command = source.CreateCommand("SELECT * FROM rystem_mail_token_link($1, $2, $3)");
        Add(command, address, providerId, subject);
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? new(reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2)) : null;
    }

    public async Task<MailScopes?> CurrentAsync(MailIdentity identity, CancellationToken ct)
    {
        if (identity.Expires is not null)
        {
            await using var check = source.CreateCommand("SELECT rystem_mail_token_check($1, $2, $3, $4)");
            Add(check, identity.TenantId, identity.PrincipalId, identity.CredentialId, identity.Address);
            return await check.ExecuteScalarAsync(ct) is true ? MailAuthenticationService.TokenScopes : null;
        }
        await using var command = source.CreateCommand("SELECT rystem_mail_auth_check($1, $2, $3, $4)");
        Add(command, identity.TenantId, identity.PrincipalId, identity.CredentialId, identity.Address);
        return await command.ExecuteScalarAsync(ct) is short scopes ? (MailScopes)scopes : null;
    }

    public ValueTask DisposeAsync() => source.DisposeAsync();

    private static void Add(NpgsqlCommand command, params object[] values)
    {
        foreach (var value in values) command.Parameters.Add(new NpgsqlParameter { Value = value });
    }
}
