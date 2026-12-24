using Rystem.CommunicationServices.Domains.Mail;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Mail;

public sealed class TransportConfigurationTests
{
    [Theory]
    [InlineData(TransportKind.PlatformRelay, "platform_relay")]
    [InlineData(TransportKind.TenantRelay, "tenant_relay")]
    [InlineData(TransportKind.Direct, "direct")]
    public void Kinds_have_stable_names(TransportKind kind, string name)
    {
        Assert.Equal(name, TransportKinds.Name(kind));
        Assert.Equal(kind, TransportKinds.Parse(name));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Direct")]
    [InlineData("relay")]
    public void Unknown_kind_names_are_refused(string? name) => Assert.Null(TransportKinds.Parse(name));

    [Fact]
    public void New_tenants_may_use_both_relays_and_not_direct()
    {
        Assert.True(TransportPolicy.Default.Allows(TransportKind.PlatformRelay));
        Assert.True(TransportPolicy.Default.Allows(TransportKind.TenantRelay));
        Assert.False(TransportPolicy.Default.Allows(TransportKind.Direct));
        Assert.False(TransportPolicy.Default.Allows((TransportKind)9));
    }

    [Theory]
    // No selection is never a selection (002-AC-02).
    [InlineData(null, true, true, false, true, TransportSelectionStatus.NotConfigured)]
    [InlineData(TransportKind.PlatformRelay, true, true, false, false, TransportSelectionStatus.Selected)]
    [InlineData(TransportKind.PlatformRelay, false, true, false, true, TransportSelectionStatus.NotAllowed)]
    [InlineData(TransportKind.TenantRelay, true, true, false, true, TransportSelectionStatus.Selected)]
    [InlineData(TransportKind.TenantRelay, true, true, false, false, TransportSelectionStatus.NotConfigured)]
    [InlineData(TransportKind.TenantRelay, true, false, false, true, TransportSelectionStatus.NotAllowed)]
    // Direct-MX is refused to a tenant not allowed to use it (002-AC-04), and until its engine exists.
    [InlineData(TransportKind.Direct, true, true, false, true, TransportSelectionStatus.NotAllowed)]
    [InlineData(TransportKind.Direct, true, true, true, true, TransportSelectionStatus.Unavailable)]
    public void Only_an_allowed_and_configured_kind_is_selected(TransportKind? kind, bool platform, bool tenant,
        bool direct, bool relaySaved, TransportSelectionStatus expected) =>
        Assert.Equal(expected, TransportRules.Evaluate(kind, new(platform, tenant, direct), relaySaved));

    [Fact]
    public void Only_the_sender_return_path_exists_today()
    {
        Assert.True(TransportRules.IsAvailable(ReturnPathMode.Sender));
        Assert.False(TransportRules.IsAvailable(ReturnPathMode.Aligned));
        Assert.False(TransportRules.IsAvailable((ReturnPathMode)0));
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    [InlineData(120, true)]
    [InlineData(121, false)]
    public void Retry_window_is_one_to_one_hundred_twenty_hours(int hours, bool valid) =>
        Assert.Equal(valid, TransportRules.IsValidRetryWindowHours(hours));

    [Theory]
    [InlineData("smtp.example.com", 587, RelayTlsMode.StartTls)]
    [InlineData("SMTP.Example.COM", 465, RelayTlsMode.ImplicitTls)]
    [InlineData("relay.bücher.example", 2525, RelayTlsMode.StartTls)]
    [InlineData("93.184.215.14", 587, RelayTlsMode.StartTls)]
    public void Tenant_relay_settings_are_normalized(string host, int port, RelayTlsMode tls)
    {
        var settings = RelaySettings.TryCreate(RelayOwner.Tenant, host, port, tls, "user@example.com", false, out var error);
        Assert.Equal(RelaySettingsError.None, error);
        Assert.NotNull(settings);
        Assert.Equal(new System.Globalization.IdnMapping().GetAscii(host).ToLowerInvariant(), settings.Host);
        Assert.Equal((port, tls, "user@example.com"), (settings.Port, settings.Tls, settings.Username));
        Assert.DoesNotContain("example", settings.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null, 587, RelayTlsMode.StartTls, "u", RelaySettingsError.Host)]
    [InlineData("", 587, RelayTlsMode.StartTls, "u", RelaySettingsError.Host)]
    [InlineData("smtp://relay.example.com", 587, RelayTlsMode.StartTls, "u", RelaySettingsError.Host)]
    [InlineData("relay.example.com\r\n", 587, RelayTlsMode.StartTls, "u", RelaySettingsError.Host)]
    [InlineData("relay", 587, RelayTlsMode.StartTls, "u", RelaySettingsError.Host)]
    [InlineData("127.1", 587, RelayTlsMode.StartTls, "u", RelaySettingsError.Host)]
    [InlineData("127.0.0.1", 587, RelayTlsMode.StartTls, "u", RelaySettingsError.Address)]
    [InlineData("169.254.169.254", 587, RelayTlsMode.StartTls, "u", RelaySettingsError.Address)]
    [InlineData("::1", 587, RelayTlsMode.StartTls, "u", RelaySettingsError.Address)]
    [InlineData("relay.example.com", 25, RelayTlsMode.StartTls, "u", RelaySettingsError.Port)]
    [InlineData("relay.example.com", 0, RelayTlsMode.StartTls, "u", RelaySettingsError.Port)]
    [InlineData("relay.example.com", null, RelayTlsMode.StartTls, "u", RelaySettingsError.Port)]
    [InlineData("relay.example.com", 587, null, "u", RelaySettingsError.Tls)]
    [InlineData("relay.example.com", 587, (RelayTlsMode)0, "u", RelaySettingsError.Tls)]
    [InlineData("relay.example.com", 587, RelayTlsMode.StartTls, null, RelaySettingsError.Username)]
    [InlineData("relay.example.com", 587, RelayTlsMode.StartTls, " ", RelaySettingsError.Username)]
    [InlineData("relay.example.com", 587, RelayTlsMode.StartTls, "u\n", RelaySettingsError.Username)]
    public void Invalid_tenant_relay_settings_are_refused(string? host, int? port, RelayTlsMode? tls, string? username,
        RelaySettingsError expected)
    {
        Assert.Null(RelaySettings.TryCreate(RelayOwner.Tenant, host, port, tls, username, false, out var error));
        Assert.Equal(expected, error);
    }

    [Fact]
    public void Platform_relay_may_use_any_port_and_private_hosts_only_when_the_deployment_allows_it()
    {
        Assert.NotNull(RelaySettings.TryCreate(RelayOwner.Platform, "mail.example.com", 25, RelayTlsMode.StartTls, "u", false, out _));
        Assert.Null(RelaySettings.TryCreate(RelayOwner.Platform, "10.0.0.5", 25, RelayTlsMode.StartTls, "u", false, out var error));
        Assert.Equal(RelaySettingsError.Address, error);
        Assert.NotNull(RelaySettings.TryCreate(RelayOwner.Platform, "10.0.0.5", 25, RelayTlsMode.StartTls, "u", true, out _));
        // An internal single-label name is a private destination too.
        Assert.Null(RelaySettings.TryCreate(RelayOwner.Platform, "mailpit", 1025, RelayTlsMode.StartTls, "u", false, out error));
        Assert.Equal(RelaySettingsError.Host, error);
        Assert.NotNull(RelaySettings.TryCreate(RelayOwner.Platform, "mailpit", 1025, RelayTlsMode.StartTls, "u", true, out _));
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("p", true)]
    [InlineData("pass word è", true)]
    [InlineData("line\nbreak", false)]
    public void Relay_password_is_bounded_without_control_characters(string? password, bool valid) =>
        Assert.Equal(valid, RelaySettings.IsValidPassword(password));

    [Fact]
    public void Overlong_credentials_are_refused()
    {
        Assert.False(RelaySettings.IsValidPassword(new string('p', 1025)));
        Assert.Null(RelaySettings.TryCreate(RelayOwner.Tenant, "relay.example.com", 587, RelayTlsMode.StartTls,
            new string('u', 257), false, out var error));
        Assert.Equal(RelaySettingsError.Username, error);
    }
}
