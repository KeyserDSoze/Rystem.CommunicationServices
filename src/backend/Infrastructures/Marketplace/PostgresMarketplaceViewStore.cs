using System.Text.Json;
using Npgsql;
using Rystem.CommunicationServices.Business.Administration;
using Rystem.CommunicationServices.Business.Marketplace;
using Rystem.CommunicationServices.Infrastructures.Administration;

namespace Rystem.CommunicationServices.Infrastructures.Marketplace;

/// <summary>An organization reads its own rows; the operator reads all through one function.</summary>
public sealed class PostgresMarketplaceViewStore(TenantDatabase database, NpgsqlDataSource authentication,
    UsageMeters meters) : IMarketplaceViewStore
{
    private const int Reports = 10;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task<bool> HasSubscriptionAsync(Guid tenantId, CancellationToken ct)
    {
        await using var scope = await database.OpenAsync(tenantId, ct);
        await using var command = new NpgsqlCommand("SELECT 1 FROM marketplace_subscriptions WHERE tenant_id = @tenant",
            scope.Connection, scope.Transaction);
        command.Parameters.AddWithValue("tenant", tenantId);
        return await command.ExecuteScalarAsync(ct) is not null;
    }

    public async Task<SubscriptionView?> FindAsync(Guid tenantId, CancellationToken ct)
    {
        await using var scope = await database.OpenAsync(tenantId, ct);
        NpgsqlCommand Command(string sql)
        {
            var command = new NpgsqlCommand(sql, scope.Connection, scope.Transaction);
            command.Parameters.AddWithValue("tenant", tenantId);
            return command;
        }

        SubscriptionView view;
        List<Allowance> allowances;
        await using (var command = Command("""
            SELECT subscription_id, state, plan_id, seats, is_test, is_free_trial, term_start, term_end, status_checked_at,
                status_error, allowances::text, usage_billed, usage_read_at, usage_days::text, fee::text
            FROM marketplace_subscriptions WHERE tenant_id = @tenant
            """))
        await using (var reader = await command.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct)) return null;
            string? Text(int i) => reader.IsDBNull(i) ? null : reader.GetString(i);
            DateTimeOffset? Time(int i) => reader.IsDBNull(i) ? null : reader.GetFieldValue<DateTimeOffset>(i);
            allowances = Text(10) is { } stored ? JsonSerializer.Deserialize<List<Allowance>>(stored, Json)! : [];
            var days = Text(13) is { } kept ? JsonSerializer.Deserialize<List<HubUsageDay>>(kept, Json)! : [];
            view = new(reader.GetString(0), reader.GetString(1), Text(2), reader.IsDBNull(3) ? null : reader.GetInt32(3),
                reader.GetBoolean(4), reader.GetBoolean(5), Time(6), Time(7), Time(8), Text(9), [],
                reader.IsDBNull(11) ? null : reader.GetBoolean(11), Time(12),
                days.OrderByDescending(x => x.Date, StringComparer.Ordinal).Select(x => new UsageDay(x.Date,
                    (x.Tags ?? []).Select(t => new TagUsage(meters.MeterOf(t.TagCode), t.TagCode, t.Quantity,
                        t.IncludedQuantity, t.BillableQuantity, t.RatedPau)).ToList(), x.UsageEvent)).ToList(), [])
            {
                Fee = Text(14) is { } fee ? JsonSerializer.Deserialize<HubFee>(fee, Json) : null
            };
        }

        // Every meter that has a tag, and any other tag or meter this organization has usage of.
        var rows = meters.Tags.Select(x => (Meter: (string?)x.Key, Tag: (string?)x.Value)).ToList();
        var waiting = new Dictionary<(string? Meter, string? Tag), long>();
        await using (var command = Command("""
            SELECT meter, tag_code, sum(quantity) FILTER (WHERE reported_at IS NULL AND lost_at IS NULL)
            FROM marketplace_usage_batches WHERE tenant_id = @tenant GROUP BY meter, tag_code
            UNION ALL
            SELECT meter, NULL, sum(quantity) FROM marketplace_usage
            WHERE tenant_id = @tenant AND batch_id IS NULL GROUP BY meter
            """))
        await using (var reader = await command.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct))
            {
                var meter = reader.GetString(0);
                var key = ((string?)meter, reader.IsDBNull(1) ? meters.Tags.GetValueOrDefault(meter) : reader.GetString(1));
                if (!rows.Contains(key)) rows.Add(key);
                if (!reader.IsDBNull(2)) waiting[key] = waiting.GetValueOrDefault(key) + reader.GetInt64(2);
            }

        // Reported within the period the hub counts (the term when the plan includes nothing).
        DateTimeOffset Since(Allowance? allowance) =>
            (allowance?.PeriodStart ?? view.TermStart)?.ToUniversalTime() ?? DateTimeOffset.UnixEpoch;

        var usage = new List<MeterUsage>();
        foreach (var row in rows)
        {
            var allowance = allowances.FirstOrDefault(x => x.TagCode == row.Tag);
            await using var command = Command("""
                SELECT COALESCE(sum(quantity), 0) FROM marketplace_usage_batches
                WHERE tenant_id = @tenant AND tag_code = @tag AND reported_at IS NOT NULL AND occurred_at >= @since
                """);
            command.Parameters.AddWithValue("tag", NpgsqlTypes.NpgsqlDbType.Text, (object?)row.Tag ?? DBNull.Value);
            command.Parameters.AddWithValue("since", Since(allowance));
            var reported = (long)(await command.ExecuteScalarAsync(ct))!;
            var pending = waiting.GetValueOrDefault(row);
            // A tag used before a change of the setting is shown only while it still has something to show.
            if (reported > 0 || pending > 0 || meters.Tags.Any(x => x.Key == row.Meter && x.Value == row.Tag))
                usage.Add(new(row.Meter, row.Tag, allowance, reported, pending));
        }

        // Each service's share of what the meters say: waiting, and reported within the same period.
        var services = new List<ServiceUsage>();
        foreach (var meter in usage.Select(x => x.Meter).OfType<string>().Distinct())
        {
            var tag = meters.Tags.GetValueOrDefault(meter);
            await using var command = Command("""
                SELECT s.id, s.name, s.archived_at IS NOT NULL, COALESCE(sum(u.quantity), 0)
                FROM organization_services s
                LEFT JOIN (marketplace_usage u LEFT JOIN marketplace_usage_batches b
                        ON b.tenant_id = u.tenant_id AND b.id = u.batch_id)
                    ON u.tenant_id = s.tenant_id AND u.service_id = s.id AND u.meter = @meter
                        AND b.lost_at IS NULL AND (b.reported_at IS NULL OR b.occurred_at >= @since)
                WHERE s.tenant_id = @tenant
                GROUP BY s.tenant_id, s.id
                HAVING s.archived_at IS NULL OR sum(u.quantity) > 0
                ORDER BY s.is_default DESC, s.created_at, s.id
                """);
            command.Parameters.AddWithValue("meter", meter);
            command.Parameters.AddWithValue("since", Since(allowances.FirstOrDefault(x => x.TagCode == tag)));
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
                services.Add(new(reader.GetGuid(0), reader.GetString(1), reader.GetBoolean(2), meter, reader.GetInt64(3)));
        }

        await using (var command = Command($"""
            SELECT meter, tag_code, quantity, created_at, reported_at, error, rated_pau, included_quantity,
                billable_quantity, remaining_quantity, lost_at IS NOT NULL
            FROM marketplace_usage_batches WHERE tenant_id = @tenant ORDER BY created_at DESC, id LIMIT {Reports}
            """))
        await using (var reader = await command.ExecuteReaderAsync(ct))
        {
            decimal? Amount(int i) => reader.IsDBNull(i) ? null : reader.GetDecimal(i);
            var reports = new List<UsageReport>();
            while (await reader.ReadAsync(ct))
            {
                var rating = new UsageRating(Amount(6), Amount(7), Amount(8), Amount(9));
                reports.Add(new(reader.GetString(0), reader.GetString(1), reader.GetInt32(2),
                    reader.GetFieldValue<DateTimeOffset>(3),
                    reader.IsDBNull(4) ? null : reader.GetFieldValue<DateTimeOffset>(4),
                    reader.IsDBNull(5) ? null : reader.GetString(5),
                    rating == new UsageRating(null, null, null, null) ? null : rating, reader.GetBoolean(10)));
            }
            return view with { Meters = usage, Reports = reports, Services = services };
        }
    }

    public async Task<string?> OverviewAsync(MembershipActor actor, CancellationToken ct)
    {
        await using var command = authentication.CreateCommand(
            "SELECT rystem_platform_marketplace_overview($1, $2, $3)::text");
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = actor.TenantId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = actor.AdministratorId });
        command.Parameters.Add(new NpgsqlParameter<long> { TypedValue = actor.Version });
        return await command.ExecuteScalarAsync(ct) as string;
    }
}
