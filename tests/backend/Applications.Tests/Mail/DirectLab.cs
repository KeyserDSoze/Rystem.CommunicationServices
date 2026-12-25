using System.Net;
using Npgsql;
using Rystem.CommunicationServices.Business.Mail;
using Rystem.CommunicationServices.Domains.Mail;
using Rystem.CommunicationServices.Infrastructures.Email;
using Rystem.CommunicationServices.Infrastructures.Mail;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Mail;

/// <summary>A lab organization that sends directly: platform settings, one checked sending address owned by one
/// delivery host, a ready sender domain and the host's restricted database role. Only the SMTP session is a double.</summary>
internal sealed class DirectLab : IAsyncDisposable
{
    public const string PublicAddress = "198.51.100.7", LocalAddress = "10.9.8.7", Ehlo = "out.platform.test";
    private readonly NpgsqlDataSource signing;

    private DirectLab(DeliveryLab lab, PostgresDeliveryStore host, NpgsqlDataSource signing, string hostConnection)
    {
        Lab = lab;
        Host = host;
        HostConnection = hostConnection;
        this.signing = signing;
    }

    public DeliveryLab Lab { get; }
    public PostgresDeliveryStore Host { get; }
    public string HostConnection { get; }
    public DeliveryNode Node { get; } = new("node-1", [IPAddress.Parse(LocalAddress)]);
    private static CancellationToken Ct => CancellationToken.None;

    public static async Task<DirectLab> CreateAsync(string scopedConnection, string schema, bool checkedAddress = true)
    {
        var lab = await DeliveryLab.CreateAsync(scopedConnection, schema, null);
        var connection = await lab.RoleAsync(DeliveryLab.HostFunctions);
        var signing = NpgsqlDataSource.Create(lab.SigningConnection);
        var host = new PostgresDeliveryStore(connection);
        await host.ValidateHostAsync(signing, Ct);
        var direct = new DirectLab(lab, host, signing, connection);
        await lab.ExecuteAsync($"""
            UPDATE email_direct_settings SET enabled=true, bounce_host='mx.platform.test', spf_include='spf.platform.test';
            INSERT INTO email_transport_policies(tenant_id,allow_platform_relay,allow_tenant_relay,allow_direct,revision)
                VALUES ('{lab.TenantId}',true,true,true,1);
            INSERT INTO email_direct_addresses(public_address,local_address,ehlo_name,static_confirmed)
                VALUES ('{PublicAddress}','{LocalAddress}','{Ehlo}',true);
            """);
        await lab.SelectAsync(TransportKind.Direct);
        await direct.ReadyAsync();
        if (checkedAddress) await lab.ExecuteAsync($"""
            INSERT INTO email_delivery_preflights(node,address_id,checked_at,address_revision,checks_revision,passed)
                SELECT 'node-1',a.id,clock_timestamp(),a.checks_revision,s.checks_revision,true
                FROM email_direct_addresses a, email_direct_settings s
            """);
        return direct;
    }

    public Task ReadyAsync(string missing = "{}") => Lab.ExecuteAsync($"""
        INSERT INTO email_sender_readiness(tenant_id,domain_id,missing,checked_at,checks_revision)
            SELECT '{Lab.TenantId}','{Lab.DomainId}','{missing}',clock_timestamp(),checks_revision FROM email_direct_settings
            ON CONFLICT (tenant_id,domain_id) DO UPDATE SET missing='{missing}',checked_at=clock_timestamp(),
                checks_revision=EXCLUDED.checks_revision
        """);

    public static PreflightResult[] Checks(PreflightOutcome spf = PreflightOutcome.Passed) =>
        Enum.GetValues<PreflightCheck>().Select(check => new PreflightResult(check,
            check == PreflightCheck.Spf ? spf : PreflightOutcome.Passed, "ok")).ToArray();

    public DeliveryService Service(IDeliveryTransport transport) => new(Host, new MimeKitEmailComposer(Lab.Policy),
        Lab.Signer, transport, Lab.Policy, TimeProvider.System, Lab.Credentials, new RelayDestinationRules(true, true),
        () => 0.5, Host, Node, [TransportKind.Direct]);

    /// <summary>Claims one unit and reserves its sending address, leaving it leased as during a session.</summary>
    public async Task<(DeliveryReference Reference, DirectReservation Reservation)> ReserveAsync()
    {
        var lease = await Host.ClaimAsync([TransportKind.Direct], Ct);
        Assert.NotNull(lease);
        var reservation = await Host.ReserveAsync(lease.Reference, Node, Ct);
        Assert.NotNull(reservation);
        return (lease.Reference, reservation);
    }

    public Task<string> WaitingAsync() => Lab.ScalarAsync<string>(
        "SELECT string_agg(concat_ws(':',state,attempts,reason),' ' ORDER BY reason NULLS FIRST,state) FROM email_outbox_deliveries");

    public async ValueTask DisposeAsync()
    {
        await Host.DisposeAsync();
        await signing.DisposeAsync();
        await Lab.DisposeAsync();
    }
}

/// <summary>Stands for the SMTP session: it passes the fence and answers what the test decides.</summary>
internal sealed class ScriptedTransport : IDeliveryTransport
{
    public RecipientState Outcome { get; set; } = RecipientState.Accepted;
    public TlsLevel? Tls { get; set; } = TlsLevel.Unverified;
    public bool Throttled { get; set; }
    public Func<Task>? BeforeFence { get; set; }
    public List<DeliveryRequest> Requests { get; } = [];
    public List<HandoffGrant> Grants { get; } = [];

    public async Task<DeliveryResult> DeliverAsync(DeliveryRequest request,
        Func<CancellationToken, Task<HandoffGrant?>> beginHandoff, CancellationToken ct)
    {
        Requests.Add(request);
        if (BeforeFence is not null) await BeforeFence();
        var grant = await beginHandoff(ct);
        if (grant is null) return new(false, [], "not_started");
        Grants.Add(grant);
        return new(true, grant.Recipients.Select(x => new RecipientOutcome(x, Outcome, Outcome == RecipientState.Accepted ? 250 : 451)).ToArray(),
            null, Tls, Throttled);
    }
}
