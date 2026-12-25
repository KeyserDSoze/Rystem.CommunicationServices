using Npgsql;
using NpgsqlTypes;
using Rystem.CommunicationServices.Business.Administration;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Business.Mail;
using Rystem.CommunicationServices.Domains.Email;
using Rystem.CommunicationServices.Infrastructures.Administration;
using Rystem.CommunicationServices.Infrastructures.Mail;

namespace Rystem.CommunicationServices.Infrastructures.Email;

public sealed class PostgresUnsubscribeListStore(TenantDatabase database) : IUnsubscribeListStore
{
    public async Task<(DomainStatus Status, IReadOnlyList<Unsubscription> Entries)> ListAsync(MembershipActor actor,
        string? afterSender, string? afterAddress, int limit, CancellationToken ct)
    {
        var sender = Normalize(afterSender);
        var address = Normalize(afterAddress);
        if (limit is < 1 or > 100 || (afterSender is null) != (afterAddress is null) ||
            afterSender is not null && (sender is null || address is null)) return (DomainStatus.Invalid, []);
        await using var scope = await database.OpenAsync(actor.TenantId, ct);
        if (!await PostgresDomainRegistrationStore.LockActorAsync(scope, actor, ct)) return (DomainStatus.Forbidden, []);
        await using var command = new NpgsqlCommand(
            "SELECT * FROM rystem_unsubscribe_list(@tenant,@actor,@version,@sender,@address,@limit)",
            scope.Connection, scope.Transaction);
        TransportSql.AddActor(command, actor);
        command.Parameters.AddWithValue("sender", NpgsqlDbType.Text, (object?)sender ?? DBNull.Value);
        command.Parameters.AddWithValue("address", NpgsqlDbType.Text, (object?)address ?? DBNull.Value);
        command.Parameters.AddWithValue("limit", limit);
        var entries = new List<Unsubscription>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            entries.Add(new(reader.GetString(0), reader.GetString(1), reader.GetFieldValue<DateTimeOffset>(2)));
        return (DomainStatus.Success, entries);
    }

    public async Task<DomainStatus> RemoveAsync(MembershipActor actor, string? senderAddress, string? address,
        CancellationToken ct)
    {
        if (Normalize(senderAddress) is not { } sender || Normalize(address) is not { } recipient)
            return DomainStatus.Invalid;
        await using var scope = await database.OpenAsync(actor.TenantId, ct);
        if (!await PostgresDomainRegistrationStore.LockActorAsync(scope, actor, ct)) return DomainStatus.Forbidden;
        await using var command = new NpgsqlCommand(
            "SELECT rystem_unsubscribe_remove(@tenant,@actor,@version,@sender,@address)", scope.Connection, scope.Transaction);
        TransportSql.AddActor(command, actor);
        command.Parameters.AddWithValue("sender", sender);
        command.Parameters.AddWithValue("address", recipient);
        var status = await command.ExecuteScalarAsync(ct) switch
        {
            1 => DomainStatus.Success,
            2 => DomainStatus.NotFound,
            _ => DomainStatus.Forbidden
        };
        if (status == DomainStatus.Success) await scope.Transaction.CommitAsync(ct);
        return status;
    }

    private static string? Normalize(string? value) => SenderAddress.Normalize(value)?.ToLowerInvariant();
}
