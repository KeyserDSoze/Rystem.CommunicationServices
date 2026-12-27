using Npgsql;

namespace Rystem.CommunicationServices.Tests.Services;

/// <summary>One organization with everything a service can own, written as the schema before services did.</summary>
public abstract class ServiceSchemaFixture : PostgresHostFixture
{
    protected readonly Guid tenant = Guid.NewGuid(), idle = Guid.NewGuid(), administrator = Guid.NewGuid();
    protected readonly Guid domain = Guid.NewGuid(), lapsed = Guid.NewGuid(), sender = Guid.NewGuid(), group = Guid.NewGuid(),
        key = Guid.NewGuid(), template = Guid.NewGuid(), principal = Guid.NewGuid(), mailbox = Guid.NewGuid(),
        alias = Guid.NewGuid();
    protected NpgsqlConnection db = null!;

    protected async Task<NpgsqlConnection> OpenAsync()
    {
        db = new NpgsqlConnection(ScopedConnection);
        await db.OpenAsync();
        return db;
    }

    protected Task SeedAsync() => Execute($"""
        INSERT INTO tenants(id,name) VALUES ('{tenant}','Acme'),('{idle}','Idle');
        INSERT INTO administrators(tenant_id,id,username,password_hash,must_change_password,version)
            VALUES ('{tenant}','{administrator}','owner','kept-hash',false,3);
        INSERT INTO email_domains(tenant_id,id,name,txt_value,claimed,verified_until) VALUES
            ('{tenant}','{domain}','mail.test',repeat('x',84),true,clock_timestamp()+interval '1 hour'),
            ('{tenant}','{lapsed}','lapsed.test',repeat('x',84),true,clock_timestamp()+interval '1 hour');
        INSERT INTO email_senders(tenant_id,id,domain_id,address) VALUES ('{tenant}','{sender}','{domain}','s@mail.test');
        INSERT INTO email_sender_groups(tenant_id,id,name) VALUES ('{tenant}','{group}','Operations');
        INSERT INTO email_sender_group_members(tenant_id,group_id,sender_id) VALUES ('{tenant}','{group}','{sender}');
        INSERT INTO email_api_keys(tenant_id,id,name,digest,created_at,expires_at)
            VALUES ('{tenant}','{key}','k',decode(repeat('00',32),'hex'),clock_timestamp(),clock_timestamp()+interval '1 day');
        INSERT INTO email_api_key_grants(tenant_id,key_id,target_kind,target_id)
            VALUES ('{tenant}','{key}',1,'{sender}'),('{tenant}','{key}',2,'{group}');
        INSERT INTO email_templates(tenant_id,id,name,all_senders,all_keys) VALUES ('{tenant}','{template}','Welcome',false,false);
        INSERT INTO email_template_senders(tenant_id,template_id,sender_id) VALUES ('{tenant}','{template}','{sender}');
        INSERT INTO email_template_keys(tenant_id,template_id,key_id) VALUES ('{tenant}','{template}','{key}');
        INSERT INTO mail_principals(tenant_id,id,login,display_name) VALUES ('{tenant}','{principal}','anna','Anna');
        INSERT INTO mail_mailboxes(tenant_id,id,kind,display_name,owner_principal_id,quota_bytes,quota_messages)
            VALUES ('{tenant}','{mailbox}',1,'Anna','{principal}',1048576,100);
        INSERT INTO mail_addresses(address,tenant_id,domain_id,mailbox_id) VALUES ('anna@mail.test','{tenant}','{domain}','{mailbox}');
        INSERT INTO mail_aliases(tenant_id,id) VALUES ('{tenant}','{alias}');
        INSERT INTO mail_addresses(address,tenant_id,domain_id,alias_id) VALUES ('team@mail.test','{tenant}','{domain}','{alias}');
        INSERT INTO mail_alias_targets(tenant_id,alias_id,mailbox_id) VALUES ('{tenant}','{alias}','{mailbox}');
        INSERT INTO mail_inbound_domains(tenant_id,domain_id,name,state,postmaster_mailbox_id,catch_all_mailbox_id)
            VALUES ('{tenant}','{domain}','mail.test',2,'{mailbox}','{mailbox}');
        WITH box AS (INSERT INTO mail_mailboxes(tenant_id,id,kind,display_name,quota_bytes,quota_messages)
            VALUES ('{tenant}',gen_random_uuid(),2,'Old',1048576,100) RETURNING id)
        INSERT INTO mail_addresses(address,tenant_id,domain_id,mailbox_id) SELECT 'old@lapsed.test','{tenant}','{lapsed}',id FROM box;
        -- An address outlives the proof of its domain; the upgrade must not stumble over it.
        UPDATE email_domains SET claimed=false, verified_until=NULL WHERE id='{lapsed}';
        INSERT INTO marketplace_subscriptions(subscription_id,tenant_id,state) VALUES ('sub-1','{tenant}','active');
        """);

    /// <summary>A queued message as the acceptance functions write it, with its delivery unit.</summary>
    protected async Task<Guid> SendAsync(string idempotency, Guid from, Guid? by = null, string origin = "api_key",
        string address = "s@mail.test", string domainName = "mail.test", Guid? under = null)
    {
        var (message, unit) = (Guid.NewGuid(), Guid.NewGuid());
        var keyId = origin == "api_key" ? $"'{by ?? key}'" : "NULL";
        await Execute($"""
            INSERT INTO email_outbox(tenant_id,id,origin,key_id,sender_id,domain_id,sender_address,domain_name,tenant_version,
                    sender_version,domain_version,idempotency_key,fingerprint,fingerprint_version,recipients,subject,text_body)
                SELECT '{tenant}','{message}','{origin}',{keyId},'{from}',d.id,'{address}','{domainName}',t.lifecycle_version,
                    s.version,d.authorization_version,'{idempotency}',decode(repeat('00',32),'hex'),1,ARRAY['a@example.org'],
                    'Subject','Body'
                FROM tenants t JOIN email_domains d ON d.tenant_id=t.id AND d.id='{under ?? domain}'
                    JOIN email_senders s ON s.tenant_id=t.id AND s.id='{from}'
                WHERE t.id='{tenant}';
            INSERT INTO email_outbox_deliveries(tenant_id,message_id,id,kind,expires_at)
                VALUES ('{tenant}','{message}','{unit}',1,clock_timestamp()+interval '1 day');
            INSERT INTO email_outbox_recipients(tenant_id,message_id,ordinal,delivery_id)
                VALUES ('{tenant}','{message}',1,'{unit}');
            """);
        return message;
    }

    protected async Task Execute(string sql)
    {
        await using var command = new NpgsqlCommand(sql, db);
        await command.ExecuteNonQueryAsync();
    }

    protected async Task<object?> Scalar(string sql)
    {
        await using var command = new NpgsqlCommand(sql, db);
        var value = await command.ExecuteScalarAsync();
        return value is DBNull ? null : value;
    }
}
