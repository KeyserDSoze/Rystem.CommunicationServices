using Npgsql;
using Rystem.CommunicationServices.Applications.Email;
using Rystem.CommunicationServices.Business.Mail;
using Rystem.CommunicationServices.Business.Mail.Dns;
using Rystem.CommunicationServices.Domains.Email;
using Rystem.CommunicationServices.Domains.Mail;
using Rystem.CommunicationServices.Infrastructures.Email;
using Rystem.CommunicationServices.Infrastructures.Mail;
using Rystem.CommunicationServices.Infrastructures.Scanning;
using Rystem.CommunicationServices.Infrastructures.Storage;
using Rystem.CommunicationServices.MailHost.Hosting;

namespace Rystem.CommunicationServices.MailHost.Delivery;

/// <summary>Claims and delivers queued units, and keeps the checks of this host's sending addresses current. Any
/// number of hosts share the queue. On shutdown it claims nothing more and lets the attempts in flight finish,
/// while the health endpoints still answer.</summary>
public sealed class DeliveryHostedService(DeliveryOptions options, IServiceProvider services,
    IHostApplicationLifetime lifetime, ILogger<DeliveryHostedService> logger) : IHostedLifecycleService, IAsyncDisposable
{
    private static readonly TimeSpan BusyDelay = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan IdleDelay = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan RecoveryDelay = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan CheckDelay = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan HeartbeatPeriod = TimeSpan.FromSeconds(30);

    private readonly CancellationTokenSource stopping = new();
    private readonly CancellationTokenSource draining = new();
    private readonly TaskCompletionSource checkedOnce = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly WorkerTelemetry telemetry = new();
    private readonly List<IAsyncDisposable> owned = [];
    private readonly List<Task> running = [];
    private QueuedSigner? signer;
    private DeliveryShares? shares;
    private Prepared? prepared;
    private volatile bool healthy;
    private volatile bool takesDirect;

    /// <summary>Delivering, with its last checks passed and not being removed.</summary>
    public bool Ready => healthy && !stopping.IsCancellationRequested && !lifetime.ApplicationStopping.IsCancellationRequested;

    /// <summary>Units of this host's kinds that are due now.</summary>
    public Task<long> BacklogAsync(CancellationToken ct) => prepared!.Store.BacklogAsync(options.Kinds, ct);

    /// <summary>Reads what the role needs before the host runs, so that a wrong setting stops the process before
    /// anything starts.</summary>
    public void Prepare()
    {
        if (!options.Enabled || prepared is not null) return;
        var configuration = services.GetRequiredService<IConfiguration>();
        _ = MailDatabase.Managed(configuration);
        if (!configuration.GetValue<bool>("EmailDkim:Enabled"))
            throw new InvalidOperationException("Delivery requires enabled DKIM.");
        var protector = DkimConfiguration.Create(configuration);

        var database = Source(configuration, "PostgresDelivery");
        var keys = Source(configuration, "PostgresDkimSigning");
        var store = new PostgresDeliveryStore(database);
        owned.Add(store);
        var signing = new PostgresDkimSigningStore(keys);
        owned.Add(signing);
        prepared = new(protector, database, keys, store, signing);
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (!options.Enabled)
        {
            logger.LogInformation("Delivery is not enabled on this host.");
            return;
        }
        Prepare();
        var (protector, database, keys, store, signing) = prepared!;
        var configuration = services.GetRequiredService<IConfiguration>();
        var environment = services.GetRequiredService<IHostEnvironment>();
        await store.ValidateHostAsync(keys, cancellationToken);
        await signing.ValidateHostAsync(database, cancellationToken);

        var policy = services.GetRequiredService<DomainAdmissionPolicy>();
        // Without content storage, submitted messages and those with attachments wait for a host that has it.
        var content = ContentStorageConfiguration.Create(configuration, environment.IsProduction());
        var spool = content is null ? null : OutboundSpoolConfiguration.Create(configuration);
        var scanner = ContentScannerConfiguration.Create(configuration);
        signer = new QueuedSigner(new CurrentDkimSigner(signing, new DkimMimeSigner(protector), policy, spool));
        var lookup = services.GetRequiredService<IDnsLookup>();
        var own = new OwnAddresses(options.LocalAddresses);
        var network = new DirectNetwork(options.Port, options.Lab, own, DirectTimeouts.Default);
        var trust = services.GetService<SmtpAdditionalTrust>();
        var transport = new Router(Relay(configuration, environment, trust), new DirectDeliveryTransport(lookup, network, trust));
        var credentials = EmailDeliveryConfiguration.CreateProtector(configuration);
        var node = new DeliveryNode(options.NodeName, options.LocalAddresses);
        shares = new DeliveryShares(options.PerOrganization);
        DeliveryService Service(IReadOnlyCollection<TransportKind> kinds) => new(store, new MimeKitEmailComposer(policy, spool),
            signer, transport, policy, TimeProvider.System, credentials,
            EmailDeliveryConfiguration.Destinations(configuration, environment), null, store, node, kinds,
            new PostgresSubmittedContentReader(store, content), content: content, scanner: scanner, shares: shares);
        var direct = options.Kinds.Contains(TransportKind.Direct);
        var delivery = Service(options.Kinds);
        // What it claims while another host can send direct mail and this one cannot.
        var others = direct ? Service(options.Kinds.Where(x => x != TransportKind.Direct).ToArray()) : delivery;
        var preflight = new PreflightRunner(lookup, network, new DeliveryPreflightEnvironment(options.EgressCheckUrl, signer));

        await store.HeartbeatAsync(node, options.Kinds, cancellationToken);
        if (direct) running.Add(Task.Run(() => CheckAsync(store, node, preflight, own), CancellationToken.None));
        else
        {
            checkedOnce.TrySetResult();
            running.Add(Task.Run(() => CheckAsync(store, node, null, own), CancellationToken.None));
        }
        for (var i = 0; i < options.MaxConcurrency; i++)
            running.Add(Task.Run(() => DeliverAsync(() => !direct || takesDirect ? delivery : others), CancellationToken.None));
    }

    // Before anything is stopped, the web server with the health endpoints included.
    public Task StoppingAsync(CancellationToken cancellationToken) => StopAsync(cancellationToken);
    public Task StartingAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (stopping.IsCancellationRequested) return;
        shares?.StopClaiming();
        await stopping.CancelAsync();
        var all = Task.WhenAll(running);
        try { await all.WaitAsync(options.Drain, cancellationToken); }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
            // What is still in flight is recorded as it stands: uncertain when data may have left.
            logger.LogWarning("Delivery attempts did not finish in time and are being cut off.");
            await draining.CancelAsync();
            await all.WaitAsync(TimeSpan.FromSeconds(15), CancellationToken.None);
        }
    }

    public async ValueTask DisposeAsync()
    {
        signer?.Dispose();
        shares?.Dispose();
        telemetry.Dispose();
        foreach (var item in owned) await item.DisposeAsync();
        stopping.Dispose();
        draining.Dispose();
    }

    private sealed record Prepared(DkimKeyProtector Protector, NpgsqlDataSource Database, NpgsqlDataSource Keys,
        PostgresDeliveryStore Store, PostgresDkimSigningStore Signing);

    private static NpgsqlDataSource Source(IConfiguration configuration, string name) =>
        configuration.GetConnectionString(name) is { Length: > 0 } connection
            ? MailDatabase.Create(configuration, name, connection)
            : throw new InvalidOperationException("Required database capability is missing.");

    private IDeliveryTransport Relay(IConfiguration configuration, IHostEnvironment environment, SmtpAdditionalTrust? trust)
    {
        SmtpRelayOptions? relay = null;
        if (options.Kinds.Contains(TransportKind.PlatformRelay) && !string.IsNullOrEmpty(configuration["EmailSmtp:Host"]))
            relay = SmtpRelayConfiguration.Create(configuration,
                requireAuthentication: !environment.IsDevelopment() && !environment.IsEnvironment("Testing"));
        return new MailKitEmailTransport(relay, new SafeSocketConnector(new SystemHostResolver()), trust);
    }

    private async Task CheckAsync(PostgresDeliveryStore store, DeliveryNode node, PreflightRunner? preflight, OwnAddresses own)
    {
        var heartbeat = DateTimeOffset.UtcNow;
        while (!stopping.IsCancellationRequested)
        {
            try
            {
                if (DateTimeOffset.UtcNow - heartbeat >= HeartbeatPeriod)
                {
                    await store.HeartbeatAsync(node, options.Kinds, stopping.Token);
                    heartbeat = DateTimeOffset.UtcNow;
                }
                if (preflight is not null)
                    foreach (var assignment in await store.ClaimPreflightAsync(node, stopping.Token))
                    {
                        own.Add(assignment.PublicAddress);
                        var results = await preflight.RunAsync(assignment, stopping.Token);
                        if (await store.CompletePreflightAsync(node, assignment, results, stopping.Token))
                            logger.LogInformation("Sending address checks completed: {Outcome}.",
                                PreflightRules.Passed(results) ? "passed" : "not passed");
                    }
                if (preflight is not null) takesDirect = await store.DirectReadyAsync(node, stopping.Token);
                // This host exports no metrics: it tells only the pauses that the API's dispatcher left.
                await telemetry.TellPausesAsync(store, logger, stopping.Token, TimeSpan.FromMinutes(5));
                healthy = true;
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested) { break; }
            catch (Exception)
            {
                healthy = false;
                logger.LogWarning("Delivery host checks failed; they are tried again.");
            }
            checkedOnce.TrySetResult();
            try { await Task.Delay(CheckDelay, stopping.Token); }
            catch (OperationCanceledException) { break; }
        }
    }

    private async Task DeliverAsync(Func<DeliveryService> current)
    {
        // Mail queued before a restart would otherwise be put back before the addresses were checked.
        try { await checkedOnce.Task.WaitAsync(stopping.Token); }
        catch (OperationCanceledException) { return; }
        while (!stopping.IsCancellationRequested)
        {
            var delay = RecoveryDelay;
            try
            {
                var result = await current().RunOnceAsync(draining.Token);
                delay = result switch
                {
                    DispatchCycleResult.Idle => IdleDelay,
                    DispatchCycleResult.RecoveryRequired => RecoveryDelay,
                    _ => BusyDelay
                };
                if (result == DispatchCycleResult.RecoveryRequired)
                    logger.LogWarning("A delivery requires durable lease recovery.");
                else if (result != DispatchCycleResult.Idle)
                    logger.LogInformation("Delivery cycle outcome: {Outcome}.", result);
            }
            catch (OperationCanceledException) when (draining.IsCancellationRequested) { break; }
            // No exception objects, message identifiers, payload, credentials or SMTP replies.
            catch (Exception) { logger.LogWarning("A delivery cycle failed; durable recovery applies."); }
            try { await Task.Delay(delay, stopping.Token); }
            catch (OperationCanceledException) { break; }
        }
    }

    private sealed class Router(IDeliveryTransport relay, IDeliveryTransport direct) : IDeliveryTransport
    {
        public Task<DeliveryResult> DeliverAsync(DeliveryRequest request,
            Func<CancellationToken, Task<HandoffGrant?>> beginHandoff, CancellationToken ct) =>
            (request.Direct is null ? relay : direct).DeliverAsync(request, beginHandoff, ct);
    }
}
