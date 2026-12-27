using System.Security.Cryptography;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Rystem.CommunicationServices.Applications.Email;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Mail;

/// <summary>Settings of webhooks: nothing is on by itself, and a setting that cannot work stops the host
/// (003-FR-019, FR-024).</summary>
public sealed class WebhookConfigurationTests
{
    private static readonly string Key = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

    private sealed class Environment(string name) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = name;
        public string ApplicationName { get; set; } = "test";
        public string ContentRootPath { get; set; } = ".";
        public IFileProvider ContentRootFileProvider { get; set; } = null!;
    }

    private static IConfiguration Config(params (string Key, string? Value)[] values) => new ConfigurationBuilder()
        .AddInMemoryCollection(values.ToDictionary(x => x.Key, x => x.Value)).Build();

    [Fact]
    public void Nothing_is_administered_or_sent_unless_asked()
    {
        Assert.False(WebhookConfiguration.Administers(Config()));
        Assert.False(WebhookConfiguration.Dispatches(Config()));
    }

    [Fact]
    public void A_key_of_32_bytes_with_its_name_is_required()
    {
        using var protector = WebhookConfiguration.Protector(Config((WebhookConfiguration.KeyId, "current"),
            (WebhookConfiguration.Key, Key)));
        Assert.NotNull(protector);
        foreach (var (id, value) in new (string?, string?)[] { (null, null), ("current", null), (null, Key),
            ("current", "not base64"), ("current", Convert.ToBase64String(new byte[16])),
            ("current", Convert.ToBase64String(new byte[32])) })
        {
            var failed = Assert.Throws<InvalidOperationException>(() => WebhookConfiguration.Protector(
                Config((WebhookConfiguration.KeyId, id), (WebhookConfiguration.Key, value))));
            if (value is not null) Assert.DoesNotContain(value, failed.Message, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("EmailDkim:WrappingKeyBase64")]
    [InlineData("EmailDelivery:CredentialKey")]
    public void The_secret_key_is_a_key_of_its_own(string other) =>
        Assert.Throws<InvalidOperationException>(() => WebhookConfiguration.Protector(Config(
            (WebhookConfiguration.KeyId, "current"), (WebhookConfiguration.Key, Key), (other, Key))));

    [Fact]
    public void Lab_destinations_are_refused_in_production()
    {
        var lab = Config((WebhookConfiguration.Lab, "true"));
        Assert.Throws<InvalidOperationException>(() => WebhookConfiguration.Destinations(lab, new Environment("Production")));
        Assert.Throws<InvalidOperationException>(() => WebhookConfiguration.Destinations(lab, new Environment("Staging")));
        var allowed = WebhookConfiguration.Destinations(lab, new Environment("Testing"));
        Assert.True(allowed.AllowPrivate && allowed.AllowAnyPort);
        var usual = WebhookConfiguration.Destinations(Config(), new Environment("Production"));
        Assert.False(usual.AllowPrivate || usual.AllowAnyPort);
    }
}
