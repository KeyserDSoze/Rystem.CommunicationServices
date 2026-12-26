using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Rystem.CommunicationServices.Applications.Marketplace;

namespace Rystem.CommunicationServices.Tests.Marketplace;

/// <summary>A test host with the marketplace on. The hub is never called: tests run the cycles themselves.</summary>
internal static class MarketplaceHost
{
    public const string ClientId = "0c1f6a52-6a3e-4d7a-9f0e-2a5c1b7d9e11";

    public static WebApplicationFactory<Program> Create(WebApplicationFactory<Program> factory, string database,
        Dictionary<string, string?>? overrides = null, bool workers = false) => factory.WithWebHostBuilder(builder =>
    {
        // Tests of single steps run the cycles themselves.
        if (!workers)
            builder.ConfigureServices(services =>
                services.Remove(services.Single(x => x.ImplementationType == typeof(MarketplaceHostedService))));
        builder.ConfigureAppConfiguration((_, config) =>
        {
            var settings = new Dictionary<string, string?>
            {
                ["ConnectionStrings:PostgresMarketplace"] = database,
                ["Marketplace:Enabled"] = "true",
                ["Marketplace:HubUrl"] = "https://hub.invalid",
                ["Marketplace:HubApiKey"] = "hub-api-key-0123456789",
                ["Marketplace:WebhookKey"] = HubWebhook.Key,
                ["Marketplace:SigningSecret"] = HubWebhook.Secret,
                ["Marketplace:PortalUrl"] = "https://localhost",
                ["Marketplace:Entra:ClientId"] = ClientId
            };
            foreach (var (key, value) in overrides ?? []) settings[key] = value;
            config.AddInMemoryCollection(settings);
        });
    });
}
