using System.Net;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Rystem.CommunicationServices.Tests;

public sealed class HttpBoundaryTests(WebApplicationFactory<Program> factory) : IClassFixture<WebApplicationFactory<Program>>
{
    private HttpClient CreateClient() => factory.WithWebHostBuilder(builder =>
        builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(
            new Dictionary<string, string?> { ["Administration:Enabled"] = "false" }))).CreateClient();

    [Fact]
    public async Task Health_is_available_under_api_without_disclosing_details()
    {
        using var client = CreateClient();
        using var response = await client.GetAsync("/api/health");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("Healthy", await response.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData("/")]
    [InlineData("/health")]
    [InlineData("/api/unknown")]
    public async Task No_unintended_public_routes(string path)
    {
        using var client = CreateClient();
        using var response = await client.GetAsync(path);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Sending_is_not_exposed_before_authentication_and_persistence()
    {
        using var client = CreateClient();
        using var response = await client.PostAsync("/api/email/send", null);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

}
