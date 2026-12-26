using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Rystem.CommunicationServices.MailHost.Tests.Hosting;

/// <summary>Entra token authentication of the mail host roles (007): a token of a user-assigned identity instead of
/// a password, only for a verified Azure Database for PostgreSQL connection.</summary>
public sealed class ManagedDatabaseTests
{
    private const string Azure = "Host=server.postgres.database.azure.com;Database=rystem;Search Path=rystem;SSL Mode=VerifyFull;Username=";

    private static readonly Dictionary<string, string[]> Capabilities = new()
    {
        ["mx"] = ["PostgresMx"],
        ["imap"] = ["PostgresMailAuth", "PostgresMailAccess"],
        ["submission"] = ["PostgresMailAuth", "PostgresMailSubmit"],
        ["delivery"] = ["PostgresDelivery", "PostgresDkimSigning"]
    };

    private static Dictionary<string, string?> Settings(string role)
    {
        var settings = new Dictionary<string, string?>
        {
            ["MailHost:Role"] = role,
            ["DatabaseAuthentication:Mode"] = "AzureManagedIdentity",
            ["ContentStorage:Mode"] = "Local",
            ["ContentStorage:Local:Path"] = Path.GetTempPath(),
            ["ContentStorage:Encryption:ActiveKeyId"] = "k1",
            ["ContentStorage:Encryption:Keys:k1"] = Convert.ToBase64String(new byte[32]),
            ["Mx:Enabled"] = "true", ["Mx:Mode"] = "Full", ["Mx:Port"] = "0", ["Mx:HealthPort"] = "0",
            ["Imap:Enabled"] = "true", ["Imap:Port"] = "0", ["Imap:HealthPort"] = "0",
            ["Submission:Enabled"] = "true", ["Submission:Port"] = "0", ["Submission:ImplicitTlsPort"] = "0",
            ["Submission:HealthPort"] = "0",
            ["MailPlatform:MxHostName"] = "mx.platform.test", ["MailPlatform:ImapHostName"] = "mx.platform.test",
            ["MailPlatform:SubmissionHostName"] = "mx.platform.test",
            ["EmailDns:ResolverAddress"] = "127.0.0.1",
            ["EmailDelivery:Enabled"] = "true", ["EmailDelivery:LocalAddresses"] = "127.0.0.1",
            ["EmailDkim:Enabled"] = "true", ["EmailDkim:WrappingKeyId"] = "k1",
            ["EmailDkim:WrappingKeyBase64"] = Convert.ToBase64String(Enumerable.Range(1, 32).Select(i => (byte)i).ToArray())
        };
        var number = 0;
        foreach (var name in Capabilities[role])
        {
            settings["ConnectionStrings:" + name] = Azure + name.ToLowerInvariant();
            settings["DatabaseAuthentication:ManagedIdentityClientIds:" + name] = $"{++number}1111111-1111-4111-8111-111111111111";
        }
        return settings;
    }

    private static string Failure(Dictionary<string, string?> settings, IHostedService? first = null)
    {
        using var host = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            foreach (var (key, value) in settings) builder.UseSetting(key, value);
            if (first is not null)
                builder.ConfigureServices(services => services.Insert(0, ServiceDescriptor.Singleton(first)));
        });
        return Assert.ThrowsAny<Exception>(() => host.CreateClient()).ToString();
    }

    [Theory]
    [InlineData("mx")]
    [InlineData("imap")]
    [InlineData("submission")]
    [InlineData("delivery")]
    public void A_role_takes_a_token_only_for_a_verified_Azure_connection_without_a_password(string role)
    {
        var name = Capabilities[role][0];
        foreach (var unsafeConnection in new[]
        {
            Azure.Replace("VerifyFull", "Require") + "x",
            Azure + "x;Password=synthetic-secret",
            Azure.Replace("server.postgres.database.azure.com", "localhost") + "x"
        })
        {
            var settings = Settings(role);
            settings["ConnectionStrings:" + name] = unsafeConnection;
            var failure = Failure(settings);
            Assert.Contains("Invalid managed database connection configuration.", failure);
            Assert.DoesNotContain("synthetic-secret", failure);
        }
    }

    [Theory]
    [InlineData("mx")]
    [InlineData("imap")]
    [InlineData("submission")]
    [InlineData("delivery")]
    public void Every_capability_needs_its_own_identity(string role)
    {
        var settings = Settings(role);
        settings.Remove("DatabaseAuthentication:ManagedIdentityClientIds:" + Capabilities[role][^1]);
        Assert.Contains("Managed database capability identity missing.", Failure(settings));
    }

    [Theory]
    [InlineData("mx")]
    [InlineData("imap")]
    [InlineData("submission")]
    [InlineData("delivery")]
    public void An_unknown_authentication_mode_is_refused(string role)
    {
        var settings = Settings(role);
        settings["DatabaseAuthentication:Mode"] = "DefaultAzureCredential";
        Assert.Contains("Unsupported database authentication mode.", Failure(settings));
    }

    [Theory]
    [InlineData("mx")]
    [InlineData("imap")]
    [InlineData("submission")]
    [InlineData("delivery")]
    public void A_wrong_setting_stops_a_role_before_anything_starts(string role)
    {
        foreach (var (key, value) in new[]
        {
            ("DatabaseAuthentication:Mode", "DefaultAzureCredential"),
            ("ConnectionStrings:" + Capabilities[role][^1], Azure + "x;Password=synthetic-secret")
        })
        {
            var settings = Settings(role);
            settings[key] = value;
            var probe = new StartProbe();
            Failure(settings, probe);
            Assert.False(probe.Started);
        }
    }

    private sealed class StartProbe : IHostedService
    {
        public bool Started { get; private set; }
        public Task StartAsync(CancellationToken cancellationToken) { Started = true; return Task.CompletedTask; }
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
