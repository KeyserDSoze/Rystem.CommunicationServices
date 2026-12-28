using Npgsql;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Business.Mail;
using Rystem.CommunicationServices.Domains.Email;
using Rystem.CommunicationServices.Infrastructures.Administration;
using Rystem.CommunicationServices.Infrastructures.Email;
using Rystem.CommunicationServices.Infrastructures.Mail;
using Rystem.CommunicationServices.Infrastructures.Scanning;
using Rystem.CommunicationServices.Infrastructures.Storage;

namespace Rystem.CommunicationServices.Applications.Email;

public sealed class OutboxDispatchHostedService(IConfiguration configuration,IServiceProvider services,
    ILogger<OutboxDispatchHostedService> logger) : BackgroundService
{
    private DeliveryService? dispatcher;
    private PostgresDeliveryStore? pauses;
    private QueuedSigner? signer;
    private DeliveryShares? shares;
    // The attempt in flight has its own signal: stopping the process must not cut off a message being handed over.
    private readonly CancellationTokenSource draining=new();
    public static readonly TimeSpan ActiveDelay=TimeSpan.FromSeconds(1);
    public static readonly TimeSpan IdleDelay=TimeSpan.FromSeconds(5);
    public static readonly TimeSpan RecoveryDelay=TimeSpan.FromSeconds(30);
    private static readonly TimeSpan PauseDelay=TimeSpan.FromSeconds(10);

    /// <summary>How long a stopping dispatcher lets the attempt in flight take.</summary>
    public static TimeSpan DrainTimeout(IConfiguration configuration)
    {
        var seconds=configuration.GetValue("EmailOutbox:DrainSeconds",120);
        if(seconds is < 1 or > 600)
            throw new InvalidOperationException("EmailOutbox:DrainSeconds is between 1 and 600.");
        return TimeSpan.FromSeconds(seconds);
    }

    /// <summary>How many messages are sent at once, and how many of those may be of one organization.</summary>
    private static (int Total,int PerOrganization) Concurrency(IConfiguration configuration)
    {
        var total=configuration.GetValue("EmailOutbox:DispatchConcurrency",8);
        if(total is < 1 or > 32)
            throw new InvalidOperationException("EmailOutbox:DispatchConcurrency is between 1 and 32.");
        var share=configuration.GetValue("EmailOutbox:DispatchPerOrganization",Math.Min(2,total));
        return share>=1 && share<=total ? (total,share) : throw new InvalidOperationException(
            "EmailOutbox:DispatchPerOrganization is between 1 and EmailOutbox:DispatchConcurrency.");
    }

    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        if (!configuration.GetValue<bool>("EmailOutbox:DispatchEnabled")) return;
        _=DrainTimeout(configuration);
        shares=new DeliveryShares(Concurrency(configuration).PerOrganization);
        if (!configuration.GetValue("Administration:Enabled",true) || !configuration.GetValue<bool>("EmailDkim:Enabled"))
            throw new InvalidOperationException("Outbox dispatch requires initialized administration and enabled DKIM.");
        var environment=services.GetRequiredService<IHostEnvironment>();
        // With a credential key, every relay can be configured in the portal and the deployment relay is optional.
        var credentials=services.GetService<ITransportCredentialProtector>();
        var relay=credentials is not null && string.IsNullOrEmpty(configuration["EmailSmtp:Host"]) ? null
            : SmtpRelayConfiguration.Create(configuration,
                requireAuthentication:!environment.IsDevelopment() && !environment.IsEnvironment("Testing"));
        if(services.GetRequiredService<IDkimKeyGenerator>() is not DkimKeyProtector protector)
            throw new InvalidOperationException("Outbox dispatch requires the configured DKIM key protector.");
        var store=services.GetRequiredService<PostgresDeliveryStore>();
        var signing=services.GetRequiredService<PostgresDkimSigningStore>();
        var runtime=services.GetRequiredService<NpgsqlDataSource>();
        var tenant=services.GetRequiredService<TenantDatabase>();
        await store.ValidateAsync(runtime,tenant,cancellationToken);
        await signing.ValidateAsync(runtime,tenant,cancellationToken);
        pauses=store;
        // Both guards require disjoint exclusive function grants, so one role cannot pass both.
        var policy=services.GetRequiredService<DomainAdmissionPolicy>();
        // Without content storage, messages submitted over SMTP wait for a dispatcher that has it.
        var content=ContentStorageConfiguration.Create(configuration,environment.IsProduction());
        // Messages with attachments are written and signed on disk, never held whole.
        var spool=content is null?null:OutboundSpoolConfiguration.Create(configuration);
        signer=new QueuedSigner(new CurrentDkimSigner(signing,new DkimMimeSigner(protector),policy,spool));
        dispatcher=new DeliveryService(store,new MimeKitEmailComposer(policy,spool),
            signer,
            new MailKitEmailTransport(relay,services.GetRequiredService<SafeSocketConnector>(),
                services.GetService<SmtpAdditionalTrust>()),
            policy,TimeProvider.System,credentials,services.GetRequiredService<RelayDestinationRules>(),
            submitted:new PostgresSubmittedContentReader(store,content),content:content,
            scanner:ContentScannerConfiguration.Create(configuration),shares:shares);
        await base.StartAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if(dispatcher is null) return;
        var telemetry=services.GetRequiredService<WorkerTelemetry>();
        var lanes=Enumerable.Range(0,Concurrency(configuration).Total)
            .Select(_=>DispatchAsync(telemetry,stoppingToken));
        await Task.WhenAll(lanes.Append(TellPausesAsync(telemetry,stoppingToken)).ToArray());
    }

    private async Task TellPausesAsync(WorkerTelemetry telemetry,CancellationToken stoppingToken)
    {
        while(!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await telemetry.TellPausesAsync(pauses!,logger,stoppingToken);
                await Task.Delay(PauseDelay,stoppingToken);
            }
            catch(OperationCanceledException) when(stoppingToken.IsCancellationRequested) { break; }
            catch(Exception)
            {
                logger.LogWarning("Automatic pauses could not be read; they are tried again.");
                try { await Task.Delay(PauseDelay,stoppingToken); }
                catch(OperationCanceledException) { break; }
            }
        }
    }

    private async Task DispatchAsync(WorkerTelemetry telemetry,CancellationToken stoppingToken)
    {
        // Nothing runs on the thread that starts the host.
        await Task.Yield();
        while(!stoppingToken.IsCancellationRequested)
        {
            var delay=RecoveryDelay;
            var cycle=telemetry.Start(EmailWorker.Dispatch);
            try
            {
                var result=await dispatcher!.RunOnceAsync(draining.Token);
                delay=result switch
                {
                    DispatchCycleResult.Idle=>IdleDelay,
                    DispatchCycleResult.RecoveryRequired=>RecoveryDelay,
                    _=>ActiveDelay
                };
                cycle.Complete(result switch
                {
                    DispatchCycleResult.Idle=>WorkerOutcome.Idle,
                    DispatchCycleResult.RecoveryRequired=>WorkerOutcome.RecoveryRequired,
                    _=>WorkerOutcome.Worked
                });
                if(result==DispatchCycleResult.RecoveryRequired)
                    logger.LogWarning("Outbox dispatch requires durable lease recovery.");
                else if(result!=DispatchCycleResult.Idle)
                    logger.LogInformation("Outbox dispatch cycle outcome: {Outcome}.",result);
            }
            catch(OperationCanceledException) when(draining.IsCancellationRequested) { cycle.Complete(WorkerOutcome.Stopped); break; }
            catch(Exception)
            {
                // No exception objects, message identifiers, payload, credentials or SMTP replies.
                logger.LogWarning("Outbox dispatch cycle failed; durable recovery applies.");
            }
            finally { cycle.Dispose(); }
            try { await Task.Delay(delay,stoppingToken); }
            catch(OperationCanceledException) when(stoppingToken.IsCancellationRequested) { break; }
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        if(dispatcher is null) return;
        // Ends the waiting between cycles; nothing more is claimed.
        shares!.StopClaiming();
        var stopped=base.StopAsync(CancellationToken.None);
        try { await stopped.WaitAsync(DrainTimeout(configuration),cancellationToken); }
        catch(Exception ex) when(ex is TimeoutException or OperationCanceledException)
        {
            // What is still in flight is recorded as it stands: uncertain when data may have left.
            logger.LogWarning("The outbox attempt in flight did not finish in time and is being cut off.");
            await draining.CancelAsync();
            await stopped.WaitAsync(TimeSpan.FromSeconds(15),CancellationToken.None);
        }
    }

    public override void Dispose()
    {
        base.Dispose();
        draining.Dispose();
        signer?.Dispose();
        shares?.Dispose();
    }
}
