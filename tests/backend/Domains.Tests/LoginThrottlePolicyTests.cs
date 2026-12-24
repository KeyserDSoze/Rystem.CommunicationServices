using System.Net;
using Rystem.CommunicationServices.Domains.Administration;
using Xunit;

namespace Rystem.CommunicationServices.Tests;

public sealed class LoginThrottlePolicyTests
{
    private static readonly Guid Account = Guid.Parse("11111111-2222-3333-4444-555555555555");
    private static readonly Guid Tenant = Guid.Parse("66666666-7777-8888-9999-000000000000");

    private static string Client(string? address) =>
        LoginThrottlePolicy.Client(address is null ? null : IPAddress.Parse(address));

    [Theory]
    [InlineData("192.0.2.1", "::ffff:192.0.2.1")]
    [InlineData("2001:db8:1:2::1", "2001:db8:1:2:ffff:ffff:ffff:ffff")]
    [InlineData(null, null)]
    public void Same_client_has_one_key(string? first, string? second) =>
        Assert.Equal(Client(first), Client(second));

    [Theory]
    [InlineData("192.0.2.1", "192.0.2.2")]
    [InlineData("2001:db8:1:2::1", "2001:db8:1:3::1")]
    [InlineData("192.0.2.1", null)]
    [InlineData("0.0.0.0", null)]
    public void Different_clients_have_different_keys(string? first, string? second) =>
        Assert.NotEqual(Client(first), Client(second));

    [Fact]
    public void Client_key_is_a_digest_and_not_the_address()
    {
        var key = Client("192.0.2.1");
        Assert.Matches("^[0-9A-F]{64}$", key);
    }

    [Fact]
    public void Known_browser_uses_only_its_own_bucket()
    {
        var digest = Enumerable.Range(0, 32).Select(x => (byte)x).ToArray();
        var buckets = LoginThrottlePolicy.Buckets(IPAddress.Parse("192.0.2.1"), Account, Tenant, "admin", digest);
        Assert.Equal("device:" + Convert.ToHexString(digest), Assert.Single(buckets));
    }

    [Fact]
    public void Unknown_browser_is_limited_by_source_then_account_and_client_then_account()
    {
        var client = Client("192.0.2.1");
        Assert.Equal(new[]
        {
            "source-login:" + client,
            "login:11111111222233334444555555555555:" + client,
            "login-account:11111111222233334444555555555555"
        }, LoginThrottlePolicy.Buckets(IPAddress.Parse("192.0.2.1"), Account, Tenant, "admin", null));
    }

    [Fact]
    public void Unknown_name_has_the_same_shape_and_never_an_account_bucket()
    {
        var client = Client("192.0.2.1");
        var name = LoginThrottlePolicy.Name(Tenant, "nobody");
        Assert.Matches("^[0-9A-F]{64}$", name);
        Assert.Equal(new[] { "source-login:" + client, "unknown:" + client + ":" + name, "unknown-account:" + name },
            LoginThrottlePolicy.Buckets(IPAddress.Parse("192.0.2.1"), null, Tenant, "nobody", null));
    }

    [Fact]
    public void Unknown_names_are_separated_by_organization_and_exact_spelling()
    {
        var names = new[]
        {
            LoginThrottlePolicy.Name(Tenant, "admin"), LoginThrottlePolicy.Name(Tenant, "Admin"),
            LoginThrottlePolicy.Name(null, "admin"), LoginThrottlePolicy.Name(Account, "admin"),
            LoginThrottlePolicy.Name(Tenant, null)
        };
        Assert.Equal(names.Length, names.Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(names[0], LoginThrottlePolicy.Name(Tenant, "admin"));
    }
}
