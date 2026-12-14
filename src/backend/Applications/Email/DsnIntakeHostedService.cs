using System.Security.Cryptography;
using Npgsql;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Infrastructures.Administration;
using Rystem.CommunicationServices.Infrastructures.Email;

namespace Rystem.CommunicationServices.Applications.Email;

public sealed class DsnIntakeHostedService(IConfiguration configuration,IServiceProvider services,
    ILogger<DsnIntakeHostedService> logger) : BackgroundService
{
    private HmacRelayAttestationVerifier? verifier;
    private AuthenticatedDsnIntake? intake;
    private DsnLocalChannel? channel;

    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        if(!configuration.GetValue<bool>("EmailDsn:IntakeEnabled")) return;
        if(!configuration.GetValue("Administration:Enabled",true))
            throw new InvalidOperationException("DSN intake requires initialized administration.");
        if(!OperatingSystem.IsLinux())
            throw new InvalidOperationException("DSN intake requires Linux.");
        var identity=configuration["EmailDsn:CollectorId"];
        var secret=configuration["EmailDsn:AttestationKeyBase64"];
        if(identity is null || secret is not {Length:44})
            throw new InvalidOperationException("Explicit DSN collector identity and attestation key are required.");
        byte[] key;
        try { key=Convert.FromBase64String(secret); }
        catch(FormatException) { throw new InvalidOperationException("Invalid DSN attestation key."); }
        try
        {
            if(key.Length!=32 || !string.Equals(Convert.ToBase64String(key),secret,StringComparison.Ordinal))
                throw new InvalidOperationException("Invalid DSN attestation key.");
            try { verifier=new HmacRelayAttestationVerifier(identity,key,TimeProvider.System); }
            catch(ArgumentException) { throw new InvalidOperationException("Invalid DSN attestation configuration."); }
        }
        finally { CryptographicOperations.ZeroMemory(key); }

        try
        {
            var correlation=services.GetRequiredService<PostgresFeedbackCorrelationStore>();
            var bounce=services.GetRequiredService<PostgresRecipientBounceStore>();
            var runtime=services.GetRequiredService<NpgsqlDataSource>();
            var tenant=services.GetRequiredService<TenantDatabase>();
            await correlation.ValidateAsync(runtime,tenant,cancellationToken);
            await bounce.ValidateAsync(runtime,tenant,cancellationToken);
            // Disjoint function allowlists prevent role reuse.
            var parser=new DeliveryStatusReportParser();
            intake=new AuthenticatedDsnIntake(verifier,new CorrelatedDsnIntake(new DsnMimeExtractor(),parser,correlation,
                new TrustedDsnApplication(parser,new RecipientBounceService(bounce))));
            channel=DsnLocalChannel.Bind(configuration["EmailDsn:SocketDirectory"]);
            await base.StartAsync(cancellationToken);
        }
        catch
        {
            channel?.Dispose();
            verifier.Dispose();
            throw;
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if(channel is null || intake is null) return;
        var telemetry=services.GetRequiredService<WorkerTelemetry>();
        while(!stoppingToken.IsCancellationRequested)
        {
            var cycle=telemetry.Start(EmailWorker.DsnIntake);
            try
            {
                await channel.AcceptOneAsync(intake.ApplyAsync,stoppingToken);
                cycle.Complete(WorkerOutcome.Completed);
            }
            catch(OperationCanceledException) when(stoppingToken.IsCancellationRequested) { cycle.Complete(WorkerOutcome.Stopped); break; }
            catch(Exception)
            {
                cycle.Dispose();
                logger.LogWarning("Local DSN intake channel failed.");
                try { await Task.Delay(TimeSpan.FromSeconds(1),stoppingToken); }
                catch(OperationCanceledException) when(stoppingToken.IsCancellationRequested) { break; }
            }
            finally { cycle.Dispose(); }
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        try { await base.StopAsync(cancellationToken); }
        finally { channel?.Dispose(); }
    }

    public override void Dispose()
    {
        base.Dispose();
        channel?.Dispose();
        verifier?.Dispose();
    }
}
