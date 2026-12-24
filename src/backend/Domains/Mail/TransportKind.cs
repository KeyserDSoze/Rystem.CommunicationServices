using System.Globalization;
using System.Net;

namespace Rystem.CommunicationServices.Domains.Mail;

public enum TransportKind { PlatformRelay = 1, TenantRelay = 2, Direct = 3 }
public enum ReturnPathMode { Sender = 1, Aligned = 2 }
public enum RelayTlsMode { StartTls = 1, ImplicitTls = 2 }
public enum TransportSelectionStatus { Selected, NotConfigured, NotAllowed, Unavailable }

public static class TransportKinds
{
    public static string Name(TransportKind kind) => kind switch
    {
        TransportKind.PlatformRelay => "platform_relay",
        TransportKind.TenantRelay => "tenant_relay",
        TransportKind.Direct => "direct",
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    public static TransportKind? Parse(string? value) => value switch
    {
        "platform_relay" => TransportKind.PlatformRelay,
        "tenant_relay" => TransportKind.TenantRelay,
        "direct" => TransportKind.Direct,
        _ => null
    };
}

/// <summary>Platform-owned: which kinds a tenant may select.</summary>
public sealed record TransportPolicy(bool AllowPlatformRelay, bool AllowTenantRelay, bool AllowDirect = false)
{
    public static TransportPolicy Default { get; } = new(true, true);

    public bool Allows(TransportKind kind) => kind switch
    {
        TransportKind.PlatformRelay => AllowPlatformRelay,
        TransportKind.TenantRelay => AllowTenantRelay,
        TransportKind.Direct => AllowDirect,
        _ => false
    };
}

/// <summary>The rule the enqueue function applies in SQL; a change here needs the same change there.</summary>
public static class TransportRules
{
    public static readonly TimeSpan MaximumRetryWindow = TimeSpan.FromHours(120);

    public static TransportSelectionStatus Evaluate(TransportKind? kind, TransportPolicy policy, bool tenantRelayConfigured) =>
        kind switch
        {
            null => TransportSelectionStatus.NotConfigured,
            { } selected when !policy.Allows(selected) => TransportSelectionStatus.NotAllowed,
            // No delivery engine for direct-MX yet: it is never selectable.
            TransportKind.Direct => TransportSelectionStatus.Unavailable,
            TransportKind.TenantRelay when !tenantRelayConfigured => TransportSelectionStatus.NotConfigured,
            _ => TransportSelectionStatus.Selected
        };

    // The aligned envelope sender needs the return-path host and tokens of feature 002 phase 7.
    public static bool IsAvailable(ReturnPathMode mode) => mode == ReturnPathMode.Sender;

    public static bool IsValidRetryWindowHours(int hours) => hours >= 1 && hours <= (int)MaximumRetryWindow.TotalHours;
}

public enum RelayOwner { Tenant, Platform }
public enum RelaySettingsError { None, Host, Address, Port, Tls, Username, Password }

/// <summary>Where a relay is and who authenticates to it. The password is never part of it.</summary>
public sealed record RelaySettings
{
    public const int MaximumUsernameLength = 256;
    public const int MaximumPasswordLength = 1024;

    private RelaySettings(string host, int port, RelayTlsMode tls, string username) =>
        (Host, Port, Tls, Username) = (host, port, tls, username);

    public string Host { get; }
    public int Port { get; }
    public RelayTlsMode Tls { get; }
    public string Username { get; }
    public override string ToString() => "RelaySettings [redacted]";

    /// <param name="allowPrivate">Whether the deployment permits non-public addresses and internal names.</param>
    public static RelaySettings? TryCreate(RelayOwner owner, string? host, int? port, RelayTlsMode? tls, string? username,
        bool allowPrivate, out RelaySettingsError error)
    {
        var normalized = NormalizeHost(host, allowPrivate, out var address);
        error = normalized is null ? RelaySettingsError.Host
            : address is not null && !allowPrivate && !PublicAddressPolicy.IsPublic(address) ? RelaySettingsError.Address
            : port is not { } number || number is < 1 or > 65535 ||
                owner == RelayOwner.Tenant && !allowPrivate && number is not (465 or 587 or 2525) ? RelaySettingsError.Port
            : tls is not { } mode || !Enum.IsDefined(mode) ? RelaySettingsError.Tls
            : string.IsNullOrWhiteSpace(username) || username.Length > MaximumUsernameLength || username.Any(char.IsControl)
                ? RelaySettingsError.Username
            : RelaySettingsError.None;
        return error == RelaySettingsError.None ? new(normalized!, port!.Value, tls!.Value, username!) : null;
    }

    public static bool IsValidPassword(string? password) =>
        password is { Length: > 0 and <= MaximumPasswordLength } && !password.Any(char.IsControl);

    private static string? NormalizeHost(string? host, bool allowSingleLabel, out IPAddress? address)
    {
        address = null;
        if (string.IsNullOrEmpty(host) || host.Length > 253 || host.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
            return null;
        // Only canonical literals: shorthand such as 127.1 would be read as an address by the socket layer.
        if (IPAddress.TryParse(host, out var literal))
        {
            if (literal.ToString() != host) return null;
            address = literal;
            return host;
        }
        try
        {
            var name = new IdnMapping { UseStd3AsciiRules = true }.GetAscii(host).ToLowerInvariant();
            var labels = name.Split('.');
            return name.Length <= 253 && labels.Length >= (allowSingleLabel ? 1 : 2) &&
                labels.All(label => label.Length is > 0 and <= 63 && label[0] != '-' && label[^1] != '-' &&
                    label.All(c => char.IsAsciiLetterOrDigit(c) || c == '-')) &&
                !labels[^1].All(char.IsAsciiDigit) ? name : null;
        }
        catch (ArgumentException) { return null; }
    }
}
