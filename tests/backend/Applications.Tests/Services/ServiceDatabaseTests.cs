using Npgsql;
using Rystem.CommunicationServices.Infrastructures.Administration;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Services;

/// <summary>The database itself keeps services apart (014-AC-02 to AC-05) and closes an archived one (AC-08),
/// whatever a writer does.</summary>
public sealed class ServiceDatabaseTests : ServiceSchemaFixture
{
    private readonly Guid app = Guid.NewGuid(), domainB = Guid.NewGuid(), senderB = Guid.NewGuid(), groupB = Guid.NewGuid(),
        keyB = Guid.NewGuid(), templateB = Guid.NewGuid(), mailboxB = Guid.NewGuid();
    private Guid first;

    private async Task<NpgsqlConnection> ReadyAsync()
    {
        await OpenAsync();
        await using var source = NpgsqlDataSource.Create(ScopedConnection);
        await new PostgresAdministratorStore(source).MigrateAsync();
        await SeedDefaultAsync();
        first = (Guid)(await Scalar($"SELECT id FROM organization_services WHERE tenant_id='{tenant}' AND is_default"))!;
        await Execute($"""
            INSERT INTO organization_services(tenant_id,id,name) VALUES ('{tenant}','{app}','App');
            INSERT INTO email_domains(tenant_id,id,name,txt_value,claimed,verified_until,service_id)
                VALUES ('{tenant}','{domainB}','app.test',repeat('x',84),true,clock_timestamp()+interval '1 hour','{app}');
            INSERT INTO email_senders(tenant_id,id,domain_id,address) VALUES ('{tenant}','{senderB}','{domainB}','s@app.test');
            INSERT INTO email_sender_groups(tenant_id,id,name,service_id) VALUES ('{tenant}','{groupB}','Operations','{app}');
            INSERT INTO email_api_keys(tenant_id,id,name,digest,created_at,expires_at,service_id) VALUES ('{tenant}','{keyB}','k',
                decode(repeat('00',32),'hex'),clock_timestamp(),clock_timestamp()+interval '1 day','{app}');
            INSERT INTO email_api_key_grants(tenant_id,key_id,target_kind,target_id) VALUES ('{tenant}','{keyB}',1,'{senderB}');
            INSERT INTO email_templates(tenant_id,id,name,service_id) VALUES ('{tenant}','{templateB}','Welcome','{app}');
            INSERT INTO mail_mailboxes(tenant_id,id,kind,display_name,quota_bytes,quota_messages,service_id)
                VALUES ('{tenant}','{mailboxB}',2,'App',1048576,100,'{app}');
            INSERT INTO mail_addresses(address,tenant_id,domain_id,mailbox_id) VALUES ('hello@app.test','{tenant}','{domainB}','{mailboxB}');
            """);
        return db;
    }

    private Task SeedDefaultAsync() => SeedAsync();

    [Fact]
    public async Task What_hangs_from_something_takes_its_service_whatever_the_writer_says()
    {
        await using var _ = await ReadyAsync();
        var other = Guid.NewGuid();

        await Execute($"""
            INSERT INTO email_senders(tenant_id,id,domain_id,address,service_id)
                VALUES ('{tenant}','{other}','{domainB}','t@app.test','{first}');
            INSERT INTO email_sender_group_members(tenant_id,group_id,sender_id,service_id)
                VALUES ('{tenant}','{groupB}','{other}','{first}');
            """);
        var message = await SendAsync("derived", senderB, keyB, address: "s@app.test", domainName: "app.test", under: domainB);

        Assert.Equal(app, await Scalar($"SELECT service_id FROM email_senders WHERE id='{other}'"));
        Assert.Equal(app, await Scalar($"SELECT service_id FROM email_sender_group_members WHERE sender_id='{other}'"));
        Assert.Equal(app, await Scalar($"SELECT service_id FROM email_outbox WHERE id='{message}'"));
        Assert.Equal(app, await Scalar($"SELECT service_id FROM marketplace_usage WHERE message_id='{message}'"));
        Assert.Equal(app, await Scalar("SELECT service_id FROM mail_addresses WHERE address='hello@app.test'"));
    }

    public static TheoryData<string> Crossings => new()
    {
        "group member", "key sender grant", "key group grant", "message key", "message template", "template sender",
        "template key", "mailbox address", "alias address", "alias destination", "postmaster", "catch-all",
        "another organization's service"
    };

    [Theory]
    [MemberData(nameof(Crossings))]
    public async Task Nothing_crosses_from_one_service_to_another(string crossing)
    {
        await using var _ = await ReadyAsync();
        var box = Guid.NewGuid();
        if (crossing is "mailbox address")
            await Execute($"""
                INSERT INTO mail_mailboxes(tenant_id,id,kind,display_name,quota_bytes,quota_messages)
                    VALUES ('{tenant}','{box}',2,'New',1048576,100)
                """);
        if (crossing is "message template") await SendAsync("crossing", sender);
        var sql = crossing switch
        {
            "group member" => $"INSERT INTO email_sender_group_members(tenant_id,group_id,sender_id) VALUES ('{tenant}','{group}','{senderB}')",
            "key sender grant" => $"INSERT INTO email_api_key_grants(tenant_id,key_id,target_kind,target_id) VALUES ('{tenant}','{key}',1,'{senderB}')",
            "key group grant" => $"INSERT INTO email_api_key_grants(tenant_id,key_id,target_kind,target_id) VALUES ('{tenant}','{key}',2,'{groupB}')",
            "message key" => null,
            "message template" => $"""
                UPDATE email_outbox SET template_id='{templateB}',template_version=1,template_locale='',
                    request_fingerprint=decode(repeat('00',32),'hex') WHERE idempotency_key='crossing'
                """,
            "template sender" => $"INSERT INTO email_template_senders(tenant_id,template_id,sender_id) VALUES ('{tenant}','{template}','{senderB}')",
            "template key" => $"INSERT INTO email_template_keys(tenant_id,template_id,key_id) VALUES ('{tenant}','{template}','{keyB}')",
            "mailbox address" => $"INSERT INTO mail_addresses(address,tenant_id,domain_id,mailbox_id) VALUES ('new@app.test','{tenant}','{domainB}','{box}')",
            "alias address" => $"""
                INSERT INTO mail_aliases(tenant_id,id) VALUES ('{tenant}','{box}');
                INSERT INTO mail_addresses(address,tenant_id,domain_id,alias_id) VALUES ('new@app.test','{tenant}','{domainB}','{box}')
                """,
            "alias destination" => $"INSERT INTO mail_alias_targets(tenant_id,alias_id,mailbox_id) VALUES ('{tenant}','{alias}','{mailboxB}')",
            "postmaster" => $"UPDATE mail_inbound_domains SET postmaster_mailbox_id='{mailboxB}' WHERE domain_id='{domain}'",
            "catch-all" => $"UPDATE mail_inbound_domains SET catch_all_mailbox_id='{mailboxB}' WHERE domain_id='{domain}'",
            _ => $"INSERT INTO email_sender_groups(tenant_id,id,name,service_id) VALUES ('{idle}','{box}','Stolen','{app}')"
        };

        var refused = await Assert.ThrowsAsync<PostgresException>(() => sql is null
            ? SendAsync("crossing", senderB, key, address: "s@app.test", domainName: "app.test", under: domainB)
            : Execute(sql));

        Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, refused.SqlState);
    }

    [Theory]
    [InlineData("email_domains")]
    [InlineData("email_senders")]
    [InlineData("email_sender_groups")]
    [InlineData("email_api_keys")]
    [InlineData("email_templates")]
    [InlineData("email_outbox")]
    [InlineData("mail_mailboxes")]
    [InlineData("mail_aliases")]
    [InlineData("mail_addresses")]
    public async Task Nothing_moves_to_another_service(string table)
    {
        await using var _ = await ReadyAsync();
        await SendAsync("moving", sender);

        var refused = await Assert.ThrowsAsync<PostgresException>(() =>
            // The address of the lapsed domain would be refused for its domain alone.
            Execute($"UPDATE {table} SET service_id='{app}' WHERE service_id='{first}'"
                + (table == "mail_addresses" ? " AND address='anna@mail.test'" : "")));

        Assert.Equal(PostgresErrorCodes.CheckViolation, refused.SqlState);
    }

    public static TheoryData<string> Additions => new()
    {
        "domain", "sender", "group", "key", "template", "mailbox", "alias", "message"
    };

    [Theory]
    [MemberData(nameof(Additions))]
    public async Task An_archived_service_takes_nothing_new(string addition)
    {
        await using var _ = await ReadyAsync();
        await Execute($"UPDATE organization_services SET archived_at=clock_timestamp() WHERE id='{app}'");
        var id = Guid.NewGuid();

        var refused = await Assert.ThrowsAsync<PostgresException>(() => addition switch
        {
            "domain" => Execute($"INSERT INTO email_domains(tenant_id,id,name,txt_value,service_id) VALUES ('{tenant}','{id}','new.test',repeat('x',84),'{app}')"),
            "sender" => Execute($"INSERT INTO email_senders(tenant_id,id,domain_id,address) VALUES ('{tenant}','{id}','{domainB}','n@app.test')"),
            "group" => Execute($"INSERT INTO email_sender_groups(tenant_id,id,name,service_id) VALUES ('{tenant}','{id}','New','{app}')"),
            "key" => Execute($"""
                INSERT INTO email_api_keys(tenant_id,id,name,digest,created_at,expires_at,service_id) VALUES ('{tenant}','{id}','n',
                    decode(repeat('00',32),'hex'),clock_timestamp(),clock_timestamp()+interval '1 day','{app}')
                """),
            "template" => Execute($"INSERT INTO email_templates(tenant_id,id,name,service_id) VALUES ('{tenant}','{id}','New','{app}')"),
            "mailbox" => Execute($"""
                INSERT INTO mail_mailboxes(tenant_id,id,kind,display_name,quota_bytes,quota_messages,service_id)
                    VALUES ('{tenant}','{id}',2,'New',1048576,100,'{app}')
                """),
            "alias" => Execute($"INSERT INTO mail_aliases(tenant_id,id,service_id) VALUES ('{tenant}','{id}','{app}')"),
            _ => SendAsync("archived", senderB, keyB, address: "s@app.test", domainName: "app.test", under: domainB)
        });

        Assert.Equal("RY410", refused.SqlState);
        // The other services are untouched.
        await SendAsync("still", sender);
    }

    [Fact]
    public async Task The_first_service_cannot_be_archived_nor_a_second_one_be_first()
    {
        await using var _ = await ReadyAsync();

        var archived = await Assert.ThrowsAsync<PostgresException>(() =>
            Execute($"UPDATE organization_services SET archived_at=clock_timestamp() WHERE id='{first}'"));
        var second = await Assert.ThrowsAsync<PostgresException>(() =>
            Execute($"UPDATE organization_services SET is_default=true WHERE id='{app}'"));
        var twice = await Assert.ThrowsAsync<PostgresException>(() =>
            Execute($"INSERT INTO organization_services(tenant_id,id,name) VALUES ('{tenant}',gen_random_uuid(),'aPP')"));

        Assert.Equal((PostgresErrorCodes.CheckViolation, PostgresErrorCodes.UniqueViolation, PostgresErrorCodes.UniqueViolation),
            (archived.SqlState, second.SqlState, twice.SqlState));
    }

    [Fact]
    public async Task A_key_is_issued_in_the_service_of_what_it_is_granted_and_never_across_two()
    {
        await using var _ = await ReadyAsync();
        await Execute($"SELECT set_config('rystem.tenant_id','{tenant}',false)");
        var (mixed, apart) = (Guid.NewGuid(), Guid.NewGuid());
        string Issue(Guid id, params Guid[] senders) => $"""
            SELECT rystem_api_key_issue('{tenant}','{administrator}',3,'{id}','k',decode(repeat('01',32),'hex'),1,
                ARRAY[{string.Join(',', senders.Select(x => $"'{x}'"))}]::uuid[],ARRAY[]::uuid[])
            """;

        Assert.Null(await Scalar(Issue(mixed, sender, senderB)));
        Assert.NotNull(await Scalar(Issue(apart, senderB)));

        Assert.Equal(app, await Scalar($"SELECT service_id FROM email_api_keys WHERE id='{apart}'"));
        Assert.Equal(0L, await Scalar($"SELECT count(*) FROM email_api_keys WHERE id='{mixed}'"));
    }
}
