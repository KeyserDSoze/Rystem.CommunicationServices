using Rystem.CommunicationServices.Applications.Email;
using Rystem.CommunicationServices.Business.Mail.Dns;
using Rystem.CommunicationServices.Domains.Email;
using Rystem.CommunicationServices.MailHost.Delivery;

var builder = WebApplication.CreateBuilder(args);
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

public partial class Program;
