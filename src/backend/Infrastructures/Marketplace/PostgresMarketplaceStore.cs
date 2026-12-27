using System.Text.Json;
using System.Text.Json.Serialization;
using Npgsql;
using NpgsqlTypes;
using Rystem.CommunicationServices.Business.Marketplace;
using Rystem.CommunicationServices.Domains.Marketplace;

namespace Rystem.CommunicationServices.Infrastructures.Marketplace;

/// <summary>The marketplace capability: the webhook and worker functions of the database, no table.</summary>
public sealed class PostgresMarketplaceStore(NpgsqlDataSource dataSource) : IMarketplaceWebhookStore, IMarketplaceWorkStore, IAsyncDisposable
{
    // Ownership transfers to the store; callers must not share this pool.
    private readonly NpgsqlDataSource source = dataSource;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        // A missing member is read as SQL null; a JSON null would not be.
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    internal static string Name(SubscriptionState state) => state switch
    {
        SubscriptionState.Active => "active",
        SubscriptionState.Suspended => "suspended",
        SubscriptionState.Unsubscribed => "unsubscribed",
        _ => "pending"
    };

    public async Task<NotificationOutcome> ApplyAsync(MarketplaceNotification notification, StateChange? change,
        NewOrganization? organization, bool missingBuyer, TimeSpan confirmDelay, CancellationToken ct)
    {
        var details = notification.Details;
        await using var command = source.CreateCommand("SELECT rystem_marketplace_event($1)");
        command.Parameters.AddWithValue(NpgsqlDbType.Jsonb, JsonSerializer.Serialize(new
        {
            notification.IdempotencyKey, notification.EventId, notification.Type, notification.SubscriptionId,
            notification.OccurredAt,
            State = change is null ? null : Name(change.State), change?.OnlyFromPending,
            details.OfferId, details.PlanId, details.Seats, details.IsTest, details.IsFreeTrial, details.TermStart,
            details.TermEnd, details.CustomerName, details.CustomerEmail,
            MissingBuyer = missingBuyer, ConfirmDelaySeconds = (int)confirmDelay.TotalSeconds,
            Organization = organization is null ? null : new
            {
                organization.TenantId, organization.AdministratorId, organization.Name, organization.Username,
                organization.Buyer.EntraTenantId, organization.Buyer.EntraObjectId, Label = organization.Buyer.Email
            }
        }, Json));
        return await command.ExecuteScalarAsync(ct) switch
        {
            "applied" => NotificationOutcome.Applied,
            "duplicate" => NotificationOutcome.Duplicate,
            _ => NotificationOutcome.Ignored
        };
    }

    public async Task<ConfirmClaim?> ClaimConfirmAsync(TimeSpan lease, CancellationToken ct)
    {
        await using var command = Command("SELECT * FROM rystem_marketplace_confirm_claim($1)", (int)lease.TotalSeconds);
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? new(reader.GetString(0), reader.GetInt32(1)) : null;
    }

    public async Task SaveConfirmAsync(string subscriptionId, ConfirmAnswer answer, TimeSpan retry, CancellationToken ct)
    {
        await using var command = Command("SELECT rystem_marketplace_confirm_result($1, $2, $3, $4)",
            subscriptionId, answer.Confirmed, Text(answer.Error), (int)retry.TotalSeconds);
        await command.ExecuteNonQueryAsync(ct);
    }

    public async Task<StatusClaim?> ClaimStatusAsync(TimeSpan lease, CancellationToken ct)
    {
        await using var command = Command("SELECT * FROM rystem_marketplace_status_claim($1)", (int)lease.TotalSeconds);
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? new(reader.GetString(0), reader.GetInt64(1)) : null;
    }

    public async Task SaveStatusAsync(StatusClaim claim, SubscriptionState? state, StatusAnswer answer, TimeSpan next,
        CancellationToken ct)
    {
        await using var command = source.CreateCommand("SELECT rystem_marketplace_status_apply($1)");
        command.Parameters.AddWithValue(NpgsqlDbType.Jsonb, JsonSerializer.Serialize(new
        {
            claim.SubscriptionId, claim.Revision, State = state is { } value ? Name(value) : null,
            answer.Status?.PlanId, answer.Status?.TermStart, answer.Status?.TermEnd, answer.Status?.Allowances,
            answer.Status?.Fee,
            answer.Error, NextSeconds = (int)next.TotalSeconds
        }, Json));
        await command.ExecuteNonQueryAsync(ct);
    }

    public async Task<UsageBatch?> ClaimUsageAsync(Guid lease, TimeSpan duration, int maximum, UsageMeters meters,
        CancellationToken ct)
    {
        await using var command = Command("SELECT * FROM rystem_marketplace_usage_claim($1, $2, $3, $4)",
            lease, (int)duration.TotalSeconds, maximum, Jsonb(meters.Tags));
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct)
            ? new(reader.GetGuid(0), reader.GetString(1), reader.GetString(2), reader.GetInt32(3),
                reader.GetFieldValue<DateTimeOffset>(4), reader.GetInt32(5))
            : null;
    }

    public async Task SaveUsageAsync(Guid batch, Guid lease, ReportAnswer answer, TimeSpan retry, CancellationToken ct)
    {
        await using var command = Command("SELECT rystem_marketplace_usage_result($1, $2, $3, $4, $5, $6)",
            batch, lease, answer.Outcome == ReportOutcome.Reported, Text(answer.Error), (int)retry.TotalSeconds,
            Jsonb(answer.Rating));
        await command.ExecuteNonQueryAsync(ct);
    }

    public async Task<string?> ClaimUsageReadAsync(TimeSpan lease, CancellationToken ct)
    {
        await using var command = Command("SELECT rystem_marketplace_usage_read_claim($1)", (int)lease.TotalSeconds);
        return await command.ExecuteScalarAsync(ct) as string;
    }

    public async Task SaveUsageReadAsync(string subscriptionId, UsageReadAnswer answer, TimeSpan retry, CancellationToken ct)
    {
        await using var command = Command("SELECT rystem_marketplace_usage_read_apply($1)", Jsonb(new
        {
            SubscriptionId = subscriptionId, answer.Usage?.Billed, answer.Usage?.Days, answer.Usage?.EndedAt, answer.Error,
            RetrySeconds = (int)retry.TotalSeconds
        }));
        await command.ExecuteNonQueryAsync(ct);
    }

    public async Task RefusedAsync(string subscriptionId, CancellationToken ct)
    {
        await using var command = Command("SELECT rystem_marketplace_refused($1)", subscriptionId);
        await command.ExecuteNonQueryAsync(ct);
    }

    public async Task PauseHubAsync(TimeSpan duration, CancellationToken ct)
    {
        await using var command = Command("SELECT rystem_marketplace_hub_pause($1)", (int)duration.TotalSeconds);
        await command.ExecuteNonQueryAsync(ct);
    }

    public async Task PurgeAsync(CancellationToken ct)
    {
        await using var command = source.CreateCommand("SELECT rystem_marketplace_purge()");
        await command.ExecuteNonQueryAsync(ct);
    }

    private NpgsqlCommand Command(string sql, params object[] values)
    {
        var command = source.CreateCommand(sql);
        foreach (var value in values) command.Parameters.Add(value as NpgsqlParameter ?? new NpgsqlParameter { Value = value });
        return command;
    }

    private static NpgsqlParameter Jsonb(object? value) => new()
    {
        NpgsqlDbType = NpgsqlDbType.Jsonb, Value = value is null ? DBNull.Value : JsonSerializer.Serialize(value, Json)
    };

    private static NpgsqlParameter Text(string? value) =>
        new() { NpgsqlDbType = NpgsqlDbType.Text, Value = (object?)value ?? DBNull.Value };

    /// <summary>The role does exactly what deploy/database grants it.</summary>
    public Task ValidateAsync(CancellationToken ct) => PostgresMarketplaceRoleGuard.ValidateAsync(source, ct);

    public ValueTask DisposeAsync() => source.DisposeAsync();
}
