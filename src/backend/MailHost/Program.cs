using Rystem.CommunicationServices.Applications.Email;
using Rystem.CommunicationServices.Business.Mail.Dns;
using Rystem.CommunicationServices.Domains.Email;
using Rystem.CommunicationServices.MailHost;
using Rystem.CommunicationServices.MailHost.Delivery;
using Rystem.CommunicationServices.MailHost.Hosting;
using Rystem.CommunicationServices.MailHost.Inbound;

if (args is ["--health-probe"])
    return await HealthProbe.RunAsync(int.TryParse(Environment.GetEnvironmentVariable("Mx__HealthPort"), out var port)
        ? port : MxOptions.DefaultHealthPort);

var builder = WebApplication.CreateBuilder(args);
// One role per process; anything but mx is read as the delivery role, which refuses other values.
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
builder.Services.AddHostedService<DeliveryHostedService>();
builder.Services.Configure<HostOptions>(x => x.ShutdownTimeout = DeliveryHostedService.DrainTimeout + TimeSpan.FromSeconds(30));

var app = builder.Build();
// A wrong setting stops the process before anything listens.
_ = app.Services.GetRequiredService<DeliveryOptions>();
app.MapGet("/api/health", () => Results.Ok());
await app.RunAsync();
return 0;

public partial class Program;
