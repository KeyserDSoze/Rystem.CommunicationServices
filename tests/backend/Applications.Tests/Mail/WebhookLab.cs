using Rystem.CommunicationServices.Business.Administration;
using Rystem.CommunicationServices.Business.Mail;
using Rystem.CommunicationServices.Infrastructures.Mail;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Mail;

/// <summary>One organization with its webhooks over the real functions: administration through the tenant
/// capability, dispatch through a role that has the dispatch functions only.</summary>
internal sealed class WebhookLab : IAsyncDisposable
{
    public const string DispatchFunctions = "rystem_webhook_claim(integer,integer), "
        + "rystem_webhook_complete(uuid,uuid,uuid,integer,integer,text,double precision), "
        + "rystem_webhook_postpone(uuid,uuid,uuid,double precision), rystem_webhook_backlog()";
    public const string Public = "hooks.example.com";
    private static CancellationToken Ct => CancellationToken.None;
    private PostgresWebhookDeliveryStore deliveries = null!;
    private int keys;

    public DeliveryLab Lab { get; private set; } = null!;
    public MembershipActor Actor => Lab.Actor;
    public FakeHostResolver Resolver { get; } = new();
    public WebhookSecretProtector Protector { get; } = new("webhook-test", Enumerable.Range(32, 32).Select(x => (byte)x).ToArray());
    public PostgresWebhookEndpointStore Endpoints { get; private set; } = null!;
    public PostgresWebhookDeliveryStore Deliveries => deliveries;
    public WebhookEndpointService Service { get; private set; } = null!;
    public string DispatchConnection { get; private set; } = "";

    public static async Task<WebhookLab> CreateAsync(string scopedConnection, string schema, bool lab = true)
    {
        var webhooks = new WebhookLab { Lab = await DeliveryLab.CreateAsync(scopedConnection, schema) };
        webhooks.Resolver.Records[Public] = ["93.184.215.14"];
        webhooks.Resolver.Records["receiver.test"] = ["127.0.0.1"];
        webhooks.DispatchConnection = await webhooks.Lab.RoleAsync(DispatchFunctions);
        webhooks.deliveries = new PostgresWebhookDeliveryStore(webhooks.DispatchConnection);
        await webhooks.deliveries.ValidateAsync(webhooks.Lab.Source, webhooks.Lab.Database, Ct);
        webhooks.Endpoints = new PostgresWebhookEndpointStore(webhooks.Lab.Database);
        webhooks.Service = new WebhookEndpointService(webhooks.Endpoints, webhooks.Protector, webhooks.Resolver,
            new WebhookRules(lab));
        return webhooks;
    }

    /// <summary>A dispatcher without jitter, over the restricted role.</summary>
    public WebhookDispatchService Dispatcher(IWebhookSender sender, IWebhookSecretProtector? protector = null,
        TimeProvider? clock = null) => new(deliveries, sender, protector ?? Protector, clock ?? TimeProvider.System, () => 0);

    /// <summary>Claims once and delivers what was claimed.</summary>
    public async Task<IReadOnlyList<WebhookAttemptResult>> RunAsync(WebhookDispatchService dispatcher, int limit = 100)
    {
        var results = new List<WebhookAttemptResult>();
        foreach (var claimed in await dispatcher.ClaimAsync(limit, Ct)) results.Add(await dispatcher.DeliverAsync(claimed, Ct));
        return results;
    }

    public async Task<(Guid Id, string Secret)> EndpointAsync(string url = $"https://{Public}/a", IReadOnlyList<string>? types = null,
        bool includeRecipient = false, bool activate = true, MembershipActor? actor = null)
    {
        var created = await Service.CreateAsync(actor ?? Actor, new(url, types, includeRecipient), Ct);
        Assert.Equal(WebhookOutcome.Done, created.Outcome);
        if (activate) await ActivateAsync(created.Id);
        return (created.Id, created.Secret!);
    }

    public Task ActivateAsync(Guid id) => Lab.ExecuteAsync($"UPDATE email_webhook_endpoints SET state='active' WHERE id='{id}'");

    public async Task<WebhookEndpoint> ReadAsync(Guid id, MembershipActor? actor = null) =>
        Assert.Single(await Endpoints.ListAsync(actor ?? Actor, Ct), x => x.Id == id);

    /// <summary>Records an event as the database's own functions do.</summary>
    public Task EventAsync(string type = "email.relayed", Guid? message = null, Guid? tenant = null) => Lab.ExecuteAsync(
        $"SELECT rystem_mail_event_append('{tenant ?? Lab.TenantId}','{type}','{message ?? Guid.NewGuid()}',0,1::smallint,1,"
        + $"NULL::smallint,NULL,NULL,'key{Interlocked.Increment(ref keys)}{Guid.NewGuid():N}')");

    public async Task<MembershipActor> OtherOrganizationAsync()
    {
        var (tenant, admin) = (Guid.NewGuid(), Guid.NewGuid());
        await Lab.ExecuteAsync($"""
            INSERT INTO tenants(id,name) VALUES ('{tenant}','Other {tenant:N}');
            INSERT INTO administrators(tenant_id,id,username,password_hash,must_change_password,version)
                VALUES ('{tenant}','{admin}','other','unused',false,0);
            """);
        return new(tenant, admin, 0);
    }

    public Task<long> CountAsync(string condition) => Lab.ScalarAsync<long>($"SELECT count(*) FROM email_webhook_deliveries WHERE {condition}");

    public Task<string> StatesAsync(Guid endpoint) => Lab.ScalarAsync<string>(
        $"SELECT string_agg(state,',' ORDER BY created_at,id) FROM email_webhook_deliveries WHERE endpoint_id='{endpoint}'");

    public async ValueTask DisposeAsync()
    {
        await deliveries.DisposeAsync();
        Protector.Dispose();
        await Lab.DisposeAsync();
    }
}
