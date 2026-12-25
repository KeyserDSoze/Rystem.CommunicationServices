using Npgsql;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Business.Mail;
using Rystem.CommunicationServices.Domains.Email;
using Rystem.CommunicationServices.Infrastructures.Administration;
using Rystem.CommunicationServices.Infrastructures.Email;
using Rystem.CommunicationServices.Infrastructures.Mail;
using Rystem.CommunicationServices.Infrastructures.Storage;

namespace Rystem.CommunicationServices.Applications.Email;

public sealed class OutboxDispatchHostedService(IConfiguration configuration,IServiceProvider services,
    ILogger<OutboxDispatchHostedService> logger) : BackgroundService
{
    private DeliveryService? dispatcher;
    public static readonly TimeSpan ActiveDelay=TimeSpan.FromSeconds(1);
    public static readonly TimeSpan IdleDelay=TimeSpan.FromSeconds(5);
    public static readonly TimeSpan RecoveryDelay=TimeSpan.FromSeconds(30);

    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        if (!configuration.GetValue<bool>("EmailOutbox:DispatchEnabled")) return;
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
        // Both guards require disjoint exclusive function grants, so one role cannot pass both.
        var policy=services.GetRequiredService<DomainAdmissionPolicy>();
        // Without content storage, messages submitted over SMTP wait for a dispatcher that has it.
        var content=ContentStorageConfiguration.Create(configuration,environment.IsProduction());
        dispatcher=new DeliveryService(store,new MimeKitEmailComposer(policy),
            new CurrentDkimSigner(signing,new DkimMimeSigner(protector),policy),
            new MailKitEmailTransport(relay,services.GetRequiredService<SafeSocketConnector>(),
                services.GetService<SmtpAdditionalTrust>()),
            policy,TimeProvider.System,credentials,services.GetRequiredService<RelayDestinationRules>(),
            submitted:new PostgresSubmittedContentReader(store,content));
        await base.StartAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if(dispatcher is null) return;
        var telemetry=services.GetRequiredService<WorkerTelemetry>();
        while(!stoppingToken.IsCancellationRequested)
        {
            var delay=RecoveryDelay;
            var cycle=telemetry.Start(EmailWorker.Dispatch);
            try
            {
                var result=await dispatcher.RunOnceAsync(stoppingToken);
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
            catch(OperationCanceledException) when(stoppingToken.IsCancellationRequested) { cycle.Complete(WorkerOutcome.Stopped); break; }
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
}
