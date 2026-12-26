using System.Net;
using System.Text;
using Azure.Core;
using Azure.Core.Pipeline;
using Microsoft.Extensions.Configuration;
using Rystem.CommunicationServices.Applications.Administration;
using Rystem.CommunicationServices.Infrastructures.Cloud;
using Xunit;

namespace Rystem.CommunicationServices.Applications.Tests;

/// <summary>On AKS a pod has no identity of its own machine: it exchanges its service account token for a token of
/// the user-assigned identity it names.</summary>
public sealed class AzureIdentityTests
{
    private static readonly Guid Tenant = Guid.Parse("11111111-2222-3333-4444-555555555555");
    private static readonly Guid Client = Guid.Parse("66666666-7777-8888-9999-aaaaaaaaaaaa");

    private static IConfiguration Configuration(params (string Key, string? Value)[] settings) =>
        new ConfigurationBuilder().AddInMemoryCollection(
            settings.Select(x => KeyValuePair.Create(x.Key, x.Value))).Build();

    private static (string, string?)[] Workload(string file, params (string, string?)[] more) =>
    [
        ("AzureIdentity:Mode", "WorkloadIdentity"), ("AZURE_TENANT_ID", Tenant.ToString()),
        ("AZURE_FEDERATED_TOKEN_FILE", file), .. more
    ];

    [Fact]
    public void Managed_identity_stays_the_default() => Assert.False(AzureIdentity.Read(Configuration()).Workload);

    [Fact]
    public void Workload_identity_reads_what_the_cluster_projects_into_the_pod()
    {
        var identity = AzureIdentity.Read(Configuration(Workload("/var/run/secrets/azure/tokens/azure-identity-token")));

        Assert.True(identity.Workload);
        Assert.Equal(Tenant.ToString(), identity.TenantId);
        Assert.Equal("/var/run/secrets/azure/tokens/azure-identity-token", identity.TokenFile);
    }

    [Theory]
    [InlineData("AzureIdentity:Mode", "Default")]
    [InlineData("AzureIdentity:Mode", "workload")]
    [InlineData("AZURE_TENANT_ID", null)]
    [InlineData("AZURE_TENANT_ID", "contoso")]
    [InlineData("AZURE_FEDERATED_TOKEN_FILE", null)]
    [InlineData("AZURE_FEDERATED_TOKEN_FILE", "token")]
    [InlineData("AZURE_AUTHORITY_HOST", "https://login.example.test/")]
    public void A_wrong_or_incomplete_setting_stops_the_process(string key, string? value)
    {
        var settings = Workload("/var/run/token").Where(x => x.Item1 != key).Append((key, value)).ToArray();
        Assert.Throws<InvalidOperationException>(() => AzureIdentity.Read(Configuration(settings)));
    }

    [Fact]
    public async Task The_service_account_token_is_exchanged_for_the_named_identity()
    {
        var folder = Directory.CreateTempSubdirectory("rystem-wi-");
        try
        {
            var file = Path.Combine(folder.FullName, "token");
            await File.WriteAllTextAsync(file, "synthetic-service-account-token");
            var exchange = new Exchange();
            var credential = AzureIdentity.Read(Configuration(Workload(file)))
                .Credential(Client.ToString(), options => options.Transport = new HttpClientTransport(exchange));

            var token = await credential.GetTokenAsync(
                new TokenRequestContext(["https://ossrdbms-aad.database.windows.net/.default"]), CancellationToken.None);

            Assert.Equal("synthetic-access-token", token.Token);
            var (address, body) = Assert.Single(exchange.Posts);
            Assert.Equal($"https://login.microsoftonline.com/{Tenant}/oauth2/v2.0/token", address);
            Assert.Contains("client_id=" + Client, body, StringComparison.Ordinal);
            Assert.Contains("client_assertion=synthetic-service-account-token", body, StringComparison.Ordinal);
        }
        finally { folder.Delete(true); }
    }

    [Fact]
    public void Workload_identity_needs_the_client_id_of_the_capability()
    {
        var identity = AzureIdentity.Read(Configuration(Workload("/var/run/token")));
        Assert.Throws<InvalidOperationException>(() => identity.Credential(null));
    }

    [Fact]
    public void The_database_refuses_an_incomplete_workload_identity_at_startup()
    {
        var configuration = Configuration(("AzureIdentity:Mode", "WorkloadIdentity"),
            ("ConnectionStrings:Postgres", "unused"),
            ("DatabaseAuthentication:ManagedIdentityClientIds:Postgres", Client.ToString()));

        Assert.Throws<InvalidOperationException>(() => AzurePostgresAuthentication.Create(configuration, "Postgres",
            "Host=synthetic.postgres.database.azure.com;Database=rystem;Username=rystem_auth;Search Path=rystem;SSL Mode=VerifyFull"));
    }

    // Every Azure client of the database, Blob, Key Vault, Data Protection and DNS must follow AzureIdentity:Mode.
    [Fact]
    public void Every_azure_client_takes_its_identity_from_one_place()
    {
        var root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "Rystem.CommunicationServices.slnx")))
            root = Path.GetDirectoryName(root) ?? throw new InvalidOperationException("Repository not found.");
        var sources = Path.Combine(root, "src", "backend");

        var elsewhere = Directory.EnumerateFiles(sources, "*.cs", SearchOption.AllDirectories)
            .Where(x => !x.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal) &&
                Path.GetFileName(x) != "AzureIdentity.cs" &&
                File.ReadAllText(x).Contains("new ManagedIdentityCredential(", StringComparison.Ordinal))
            .Select(x => Path.GetRelativePath(sources, x)).Order().ToArray();

        Assert.Empty(elsewhere);
    }

    private sealed class Exchange : HttpMessageHandler
    {
        public List<(string Address, string Body)> Posts { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Method != HttpMethod.Post) return new(HttpStatusCode.NotFound);
            Posts.Add((request.RequestUri!.GetLeftPart(UriPartial.Path), await request.Content!.ReadAsStringAsync(ct)));
            return new(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"token_type":"Bearer","expires_in":3600,"access_token":"synthetic-access-token"}""",
                    Encoding.UTF8, "application/json")
            };
        }
    }
}
