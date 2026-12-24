using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Rystem.CommunicationServices.Infrastructures.Dns.AzureDns;
using Rystem.CommunicationServices.Tests.Mail;
using Xunit;

namespace Rystem.CommunicationServices.Tests;

/// <summary>Hosts with provisioning on, a fake Azure behind them and every log line captured.</summary>
public abstract class DnsProvisioningFixture : TransportFixture
{
    protected const string Connections = "/api/admin/email/dns/connections";
    protected const string Domains = "/api/admin/email/domains";
    protected const string Zone = "rystem.com";
    protected const string Name = "mail.rystem.com";
    protected const string Consent = "dns-consent-v1";
    protected const string Resource = "/subscriptions/" + FakeAzureDns.Subscription + "/resourceGroups/" +
        FakeAzureDns.ResourceGroup + "/providers/Microsoft.Network/dnsZones/" + Zone;
    protected static readonly string IdentityClientId = "8a7e5c3d-1111-4222-8333-944455556666";
    private protected readonly FakeAzureDns azure = new(Zone, ["ns1.provider.test", "ns2.provider.test"]);
    private protected readonly CapturedLogs logs = new();

    protected static Dictionary<string, string?> Provisioning => new()
    {
        ["EmailDns:Provisioning:Enabled"] = "true",
        ["EmailDns:Provisioning:AzureDns:Enabled"] = "true",
        ["EmailDns:Provisioning:AzureDns:ManagedIdentityClientId"] = IdentityClientId,
        ["EmailDns:Provisioning:WrappingKeyId"] = "dns-test-v1",
        ["EmailDns:Provisioning:WrappingKeyBase64"] = Convert.ToBase64String(Enumerable.Range(100, 32).Select(x => (byte)x).ToArray())
    };

    protected WebApplicationFactory<Program> ProvisioningHost(Dictionary<string, string?>? changes = null)
    {
        var settings = Provisioning;
        foreach (var (name, value) in changes ?? []) settings[name] = value;
        return Host(settings).WithWebHostBuilder(builder =>
        {
            builder.ConfigureLogging(logging => logging.AddProvider(logs).SetMinimumLevel(LogLevel.Trace));
            builder.ConfigureServices(services => services.AddSingleton(new AzureDnsHttp(azure)));
        });
    }

    private protected static object ServicePrincipal(string secret, string resource = Resource, bool accepted = true,
        string consent = Consent, string[]? types = null) => new
    {
        provider = "azure_dns", credential = "service_principal", zoneResourceId = resource, recordTypes = types ?? ["TXT", "MX"],
        consentVersion = consent, accepted, directoryId = Guid.NewGuid(), applicationId = Guid.NewGuid(), clientSecret = secret
    };

    private protected static object ManagedIdentity(string resource = Resource) => new
    {
        provider = "azure_dns", credential = "managed_identity", zoneResourceId = resource, recordTypes = new[] { "TXT", "MX" },
        consentVersion = Consent, accepted = true
    };

    private protected static async Task<JsonElement> RegisterAsync(TestBrowser browser, string name = Name)
    {
        using var response = await browser.SendAsync(HttpMethod.Post, Domains, new { name });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private protected static async Task<(HttpStatusCode Status, JsonElement Body)> PostJsonAsync(TestBrowser browser, string path, object body)
    {
        using var response = await browser.SendAsync(HttpMethod.Post, path, body);
        var text = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone());
    }

    private protected static async Task<JsonElement> CreateAsync(TestBrowser browser, object request)
    {
        var (status, body) = await PostJsonAsync(browser, Connections, request);
        Assert.True(status == HttpStatusCode.Created, $"{status}: {body}");
        return body;
    }

    private protected static void Refused((HttpStatusCode Status, JsonElement Body) answer, HttpStatusCode status, string code)
    {
        Assert.Equal((status, code), (answer.Status, answer.Body.GetProperty("code").GetString()));
    }
}

internal sealed class CapturedLogs : ILoggerProvider
{
    private readonly ConcurrentQueue<string> lines = new();
    public string Text => string.Join('\n', lines);
    public ILogger CreateLogger(string categoryName) => new Capture(lines);
    public void Dispose() { }
    private sealed class Capture(ConcurrentQueue<string> lines) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => lines.Enqueue(formatter(state, exception) + " " + exception);
    }
}
