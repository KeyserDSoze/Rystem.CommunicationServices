using Npgsql;
using Rystem.CommunicationServices.Infrastructures.Mail;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Mail;

/// <summary>The listener faces the Internet: its database role runs the four feedback functions and nothing else
/// (004-FR-033).</summary>
[Collection("DKIM signing")]
public sealed class MxFeedbackRoleTests : PostgresHostFixture
{
    private const string Functions = ComplaintTests.MxFunctions;
    private static CancellationToken Ct => CancellationToken.None;

    [Fact]
    public async Task Only_the_four_feedback_functions_pass_the_guard()
    {
        await using var lab = await DeliveryLab.CreateAsync(ScopedConnection, schema, null);
        await using (var exact = new PostgresReturnPathStore(await lab.RoleAsync(Functions)))
            await exact.ValidateAsync(Ct);
        foreach (var extra in new[]
        {
            "rystem_api_key_bounce_record(uuid,uuid,text,integer)", "rystem_api_key_feedback_resolve(uuid)",
            "rystem_delivery_claim(integer[])", "rystem_suppression_record(uuid,text,uuid)",
            "rystem_suppression_complaint(uuid,text,uuid)", "rystem_sending_complaint(uuid,timestamptz,integer)"
        })
        {
            await using var more = new PostgresReturnPathStore(await lab.RoleAsync(Functions + ", " + extra));
            await Assert.ThrowsAsync<InvalidOperationException>(() => more.ValidateAsync(Ct));
        }
        await using (var fewer = new PostgresReturnPathStore(await lab.RoleAsync("rystem_feedback_accepts(text)")))
            await Assert.ThrowsAsync<InvalidOperationException>(() => fewer.ValidateAsync(Ct));

        var connection = await lab.RoleAsync(Functions);
        var role = new NpgsqlConnectionStringBuilder(connection).Username;
        await lab.ExecuteAsync($"GRANT SELECT ON email_outbox TO {role}");
        await using var reading = new PostgresReturnPathStore(connection);
        await Assert.ThrowsAsync<InvalidOperationException>(() => reading.ValidateAsync(Ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => reading.AcceptsHostAsync("bounce.mail.test", Ct));
    }

    [Fact]
    public async Task The_role_reads_no_table_and_nobody_else_gets_the_functions()
    {
        await using var lab = await DeliveryLab.CreateAsync(ScopedConnection, schema, null);
        await using var source = NpgsqlDataSource.Create(await lab.RoleAsync(Functions));
        foreach (var sql in new[] { "SELECT * FROM email_outbox", "SELECT * FROM email_domains", "SELECT * FROM tenants",
            "SELECT * FROM email_complaints", "SELECT * FROM email_direct_settings" })
        {
            await using var command = source.CreateCommand(sql);
            Assert.Equal("42501", (await Assert.ThrowsAsync<PostgresException>(() => command.ExecuteNonQueryAsync())).SqlState);
        }
        Assert.Equal(0L, await lab.ScalarAsync<long>($"""
            SELECT count(*) FROM pg_proc p CROSS JOIN LATERAL aclexplode(COALESCE(p.proacl, acldefault('f', p.proowner))) a
            WHERE p.pronamespace='{schema}'::regnamespace AND p.proname LIKE 'rystem\_feedback\_%' AND a.grantee=0
            """));
    }
}
