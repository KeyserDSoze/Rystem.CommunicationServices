using Rystem.CommunicationServices.Applications.Administration;
using Rystem.CommunicationServices.Applications.Email;
using Rystem.CommunicationServices.Business.Mail.Dns;
using Rystem.CommunicationServices.Domains.Email;
using Rystem.CommunicationServices.MailHost;
using Rystem.CommunicationServices.MailHost.Delivery;
using Rystem.CommunicationServices.MailHost.Hosting;
using Rystem.CommunicationServices.MailHost.Imap;
using Rystem.CommunicationServices.MailHost.Inbound;
using Rystem.CommunicationServices.MailHost.Submission;

if (args is ["--health-probe"])
    return await HealthProbe.RunAsync(HealthProbe.Port(Environment.GetEnvironmentVariable));

var builder = WebApplication.CreateBuilder(args);
if (string.Equals(builder.Configuration["MailHost:Role"], nameof(MailHostRole.Imap), StringComparison.OrdinalIgnoreCase))
{
    await ImapApplication.Build(builder).RunAsync();
    return 0;
}
if (string.Equals(builder.Configuration["MailHost:Role"], nameof(MailHostRole.Submission), StringComparison.OrdinalIgnoreCase))
{
    await SubmissionApplication.Build(builder).RunAsync();
    return 0;
}
// One role per process; anything but mx, imap or submission is read as the delivery role, which refuses other values.
if (string.Equals(builder.Configuration["MailHost:Role"], nameof(MailHostRole.Mx), StringComparison.OrdinalIgnoreCase))
{
    await MxApplication.Build(builder).RunAsync();
    return 0;
}
builder.Services.AddSingleton(sp => DeliveryOptions.Read(sp.GetRequiredService<IConfiguration>(),
    sp.GetRequiredService<IHostEnvironment>()));
builder.Services.AddSingleton(sp =>
{
    var config = sp.GetRequiredService<IConfiguration>();
    var environment = sp.GetRequiredService<IHostEnvironment>();
    var testing = environment.IsDevelopment() || environment.IsEnvironment("Testing");
    var allowTestDomains = config.GetValue("EmailDns:AllowTestDomains", environment.IsEnvironment("Testing"));
    if (!testing && allowTestDomains)
        throw new InvalidOperationException("Test DNS domains cannot be enabled in production.");
    var policy = new DomainAdmissionPolicy(testing && allowTestDomains);
    policy.ValidateSnapshot();
    return policy;
});
builder.Services.AddSingleton<IDnsLookup>(sp =>
{
    var config = sp.GetRequiredService<IConfiguration>();
    var environment = sp.GetRequiredService<IHostEnvironment>();
    return DnsResolverConfiguration.Create(config["EmailDns:ResolverAddress"], config.GetValue("EmailDns:ResolverPort", 53),
        config.GetValue<bool>("EmailDns:RequireAuthenticatedData"),
        environment.IsDevelopment() || environment.IsEnvironment("Testing"));
});
builder.Services.AddSingleton<DeliveryHostedService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<DeliveryHostedService>());
builder.Services.AddOptions<HostOptions>().Configure<DeliveryOptions>((x, options) =>
    x.ShutdownTimeout = options.Drain + TimeSpan.FromSeconds(30));

var app = builder.Build();
// A wrong setting stops the process before anything listens.
var delivery = app.Services.GetRequiredService<DeliveryHostedService>();
delivery.Prepare();
app.MapGet("/api/health", () => Results.Ok());
app.MapGet("/health/live", () => Results.Ok());
app.MapGet("/health/ready", () => delivery.Ready ? Results.Ok() : Results.StatusCode(503));
if (app.Configuration.GetValue<bool>(ScalingMetrics.Setting) && app.Services.GetRequiredService<DeliveryOptions>().Enabled)
    app.MapScalingMetrics(ScalingMetrics.Cached("rystem_delivery_backlog", delivery.BacklogAsync));
await app.RunAsync();
return 0;

public partial class Program;
