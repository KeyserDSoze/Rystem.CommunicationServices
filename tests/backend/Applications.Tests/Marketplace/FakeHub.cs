using System.Collections.Concurrent;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Rystem.CommunicationServices.Tests.Marketplace;

/// <summary>The hub calls of section 4 of its contract, on loopback. Each test sets what it answers.</summary>
public sealed class FakeHub : IAsyncDisposable
{
    public sealed record Call(string Method, string Path, string Query, string? ApiKey, string? IdempotencyKey, string Body);

    private WebApplication app = null!;
    public ConcurrentQueue<Call> Calls { get; } = new();
    public Uri Url { get; private set; } = null!;
    public Func<Call, Task<(int Status, string Body)>> Answer { get; set; } = _ => Task.FromResult((404, ""));

    public static async Task<FakeHub> StartAsync()
    {
        var hub = new FakeHub();
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        hub.app = builder.Build();
        hub.app.Run(async http =>
        {
            using var reader = new StreamReader(http.Request.Body, Encoding.UTF8);
            var call = new Call(http.Request.Method, http.Request.Path.Value!, http.Request.QueryString.Value ?? "",
                http.Request.Headers["X-API-Key"].FirstOrDefault(), http.Request.Headers["Idempotency-Key"].FirstOrDefault(),
                await reader.ReadToEndAsync());
            hub.Calls.Enqueue(call);
            var (status, body) = await hub.Answer(call);
            http.Response.StatusCode = status;
            http.Response.ContentType = "application/json";
            await http.Response.WriteAsync(body);
        });
        await hub.app.StartAsync();
        hub.Url = new(hub.app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First());
        return hub;
    }

    public void Always(int status, string body) => Answer = _ => Task.FromResult((status, body));

    public static string Error(string code) => $$$"""{"error":{"code":"{{{code}}}","message":"refused","correlationId":"x"}}""";

    /// <summary>The recurring part of the price, as the status of a hub that charges one returns it (section 4.3).</summary>
    private const string Fee = """
        "fee":{"accrual":"upfront_subscription_month","monthlyPau":2900,"accruedPau":0,
          "periodStart":"2026-12-15T00:00:00+00:00","periodEnd":"2027-01-15T00:00:00+00:00"},
        """;

    public static string Status(string marketplace, string license, string plan = "business", int included = 1000,
        int used = 0, bool fee = false) => $$$"""
        {"tenantId":"t","offerId":"mail-offer","planId":"{{{plan}}}","subscriptionId":"sub-1",
         "marketplaceStatus":"{{{marketplace}}}","licenseStatus":"{{{license}}}",
         "allowances":[{"tagCode":"email_sent","includedQuantity":{{{included}}},"usedQuantity":{{{used}}},
           "remainingQuantity":{{{Math.Max(0, included - used)}}},"billableQuantity":{{{Math.Max(0, used - included)}}},
           "periodStart":"2026-12-15T00:00:00+00:00","periodEnd":"2027-01-15T00:00:00+00:00"}],
         {{{(fee ? Fee : "")}}}
         "term":{"startDate":"2026-12-15T00:00:00+00:00","endDate":"2027-12-15T00:00:00+00:00"}}
        """;

    /// <summary>Section 4.4 of the contract: the second tag of the day has not been rated.</summary>
    public static string Reconciliation(string subscription = "sub-1", bool billed = true, DateTimeOffset? endedAt = null,
        string marketplace = "Subscribed") => $$$"""
        {"subscriptionId":"{{{subscription}}}","marketplaceStatus":"{{{marketplace}}}","billed":{{{(billed ? "true" : "false")}}},
         "meteredThrough":"2026-12-25","endedAt":{{{(endedAt is { } ended ? $"\"{ended:O}\"" : "null")}}},"allowances":[],
         "days":[
           {"date":"2026-12-24","tags":[{"tagCode":"email_sent","events":1,"quantity":10,"includedQuantity":10,
              "billableQuantity":0,"ratedPau":0}],"usageEvent":null},
           {"date":"2026-12-25","tags":[
              {"tagCode":"email_sent","events":4,"quantity":1015,"includedQuantity":1000,"billableQuantity":15,
               "ratedPau":30.1235},
              {"tagCode":"later","events":1,"quantity":2}],
            "usageEvent":{"dimension":"agic-pau","planId":"business","quantity":124,"dueQuantity":123.5483871,
              "feePau":93.5483871,"latePau":12.5,"status":"accepted","microsoftUsageEventId":"m-1"}}],
         "otherUsageEvents":[]}
        """;

    public async ValueTask DisposeAsync() => await app.DisposeAsync();
}
