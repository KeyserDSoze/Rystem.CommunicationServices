using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Rystem.CommunicationServices.Client.Tests;

public sealed class WebhookSampleTests : IInbox
{
    private const string Secret = "whsec_AAECAwQFBgcICQoLDA0ODxAREhMUFRYXGBkaGxwdHh8=";
    private readonly List<EmailEvent> received = [];

    Task IInbox.AddOnceAsync(EmailEvent notification, CancellationToken cancellationToken)
    {
        received.Add(notification);
        return Task.CompletedTask;
    }

    private async Task<WebApplication> ReceiverAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        var app = builder.Build();
        WebhookSample.Map(app, Secret, this);
        await app.StartAsync();
        return app;
    }

    private static HttpRequestMessage Delivery(byte[] body, string id = "evt_1")
    {
        var sent = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        byte[] signed = [.. Encoding.ASCII.GetBytes($"{id}.{sent}."), .. body];
        var request = new HttpRequestMessage(HttpMethod.Post, "/webhooks/rystem") { Content = new ByteArrayContent(body) };
        request.Headers.Add("webhook-id", id);
        request.Headers.Add("webhook-timestamp", sent);
        request.Headers.Add("webhook-signature",
            "v1," + Convert.ToBase64String(HMACSHA256.HashData(Convert.FromBase64String(Secret[6..]), signed)));
        return request;
    }

    [Fact]
    public async Task The_sample_takes_a_signed_delivery()
    {
        await using var app = await ReceiverAsync();
        using var answer = await app.GetTestClient().SendAsync(Delivery("""
            {"specVersion":"1","id":"evt_1","type":"webhook.test","occurredAt":"2026-12-24T12:00:00Z",
             "tenantId":"22222222-2222-4222-8222-222222222222","data":{}}
            """u8.ToArray()));
        Assert.Equal(HttpStatusCode.NoContent, answer.StatusCode);
        Assert.Equal("evt_1", Assert.Single(received).Id);
    }

    [Theory]
    [InlineData(16 * 1024 + 1)]
    [InlineData(8 * 1024 * 1024)]
    public async Task The_sample_stops_reading_a_body_no_delivery_has(int length)
    {
        await using var app = await ReceiverAsync();
        // Anyone can post to the address: the size is refused before the signature is looked at.
        using var answer = await app.GetTestClient().PostAsync("/webhooks/rystem", new ByteArrayContent(new byte[length]));
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, answer.StatusCode);
        Assert.Empty(received);
    }

    [Fact]
    public void The_README_shows_the_sample_that_is_run()
    {
        string Lines(string text) => string.Join('\n', text.ReplaceLineEndings("\n").Split('\n').Select(x => x.Trim()))
            .Trim();
        var source = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "WebhookSample.cs.txt"));
        var compiled = source[(source.IndexOf("// sample-begin", StringComparison.Ordinal) + "// sample-begin".Length)..
            source.IndexOf("// sample-end", StringComparison.Ordinal)];
        var readme = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "PackageReadme.md")).ReplaceLineEndings("\n");
        var shown = readme.Split("```csharp\n").Select(x => x.Split("\n```")[0]).Single(x => x.Contains("/webhooks/rystem"));
        Assert.Equal(Lines(compiled), Lines(shown));
    }
}
