using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Serialization;
using Rystem.CommunicationServices.Business.Administration;
using Rystem.CommunicationServices.Domains.Mail;

namespace Rystem.CommunicationServices.Business.Mail;

/// <summary>Shared limits across delivery hosts (002-FR-028).</summary>
public sealed record DirectLimits(int DestinationSessions, int DestinationPerMinute, int AddressSessions,
    int TenantConcurrent, int TenantPerMinute)
{
    public static DirectLimits Default { get; } = new(2, 30, 20, 10, 100);
}

public sealed record DirectSettings(string? BounceHost, string? SpfInclude, string ReturnPathLabel,
    IReadOnlyList<string> ProbeDomains, IReadOnlyList<string> Blocklists, DirectLimits Limits, IReadOnlyList<int> WarmupCaps);

public sealed record DirectAddress(Guid? Id, string PublicAddress, string LocalAddress, string EhloName, bool Enabled,
    bool Paused, bool StaticConfirmed, bool Warmup, long ExpectedRevision);

public enum DirectOutcome { Success, Forbidden, VersionConflict, NotFound, Invalid, PreflightRequired }

/// <summary>Platform administration of direct delivery; every operation checks the actor again in the database.</summary>
public interface IDirectPlatformStore
{
    /// <returns>Null when the actor is not the platform administrator.</returns>
    Task<JsonElement?> ReadAsync(MembershipActor actor, CancellationToken ct);
    Task<DirectOutcome> SaveSettingsAsync(MembershipActor actor, DirectSettings settings, long expectedRevision,
        CancellationToken ct);
    Task<DirectOutcome> EnableAsync(MembershipActor actor, bool enabled, long expectedRevision, CancellationToken ct);
    Task<DirectOutcome> SaveAddressAsync(MembershipActor actor, DirectAddress address, CancellationToken ct);
    Task<DirectOutcome> RequestPreflightAsync(MembershipActor actor, CancellationToken ct);
    /// <param name="paused">Null reads the current state.</param>
    Task<(DirectOutcome Outcome, bool Paused)> PauseAsync(MembershipActor actor, Guid organization, bool? paused,
        CancellationToken ct);
}

public sealed record DirectLimitsInput(int? DestinationSessions, int? DestinationPerMinute, int? AddressSessions,
    int? TenantConcurrent, int? TenantPerMinute);

public sealed record DirectSettingsInput(string? BounceHost, string? SpfInclude, string? ReturnPathLabel,
    IReadOnlyList<string?>? ProbeDomains, IReadOnlyList<string?>? Blocklists, DirectLimitsInput? Limits,
    IReadOnlyList<int>? WarmupCaps, long? ExpectedRevision);

public sealed record DirectAddressInput(Guid? Id, string? PublicAddress, string? LocalAddress, string? EhloName,
    bool? Enabled, bool? Paused, bool? StaticConfirmed, bool? Warmup, long? ExpectedRevision);

/// <summary>Validates what the platform administrator enters; the database checks the actor and the revision.</summary>
public sealed class DirectPlatformService(IDirectPlatformStore store)
{
    public Task<JsonElement?> ReadAsync(MembershipActor actor, CancellationToken ct) => store.ReadAsync(actor, ct);

    public Task<DirectOutcome> SaveSettingsAsync(MembershipActor actor, DirectSettingsInput input, CancellationToken ct)
    {
        var bounce = Optional(input.BounceHost, out var bounceValid);
        var spf = Optional(input.SpfInclude, out var spfValid);
        var probes = Names(input.ProbeDomains, 0);
        var blocklists = Names(input.Blocklists, 1);
        if (!bounceValid || !spfValid || probes is null || blocklists is null ||
            !ReturnPathAddress.IsValidLabel(input.ReturnPathLabel) ||
            input.Limits is not
            {
                DestinationSessions: { } destinationSessions and >= 1 and <= 100,
                DestinationPerMinute: { } destinationMinute and >= 1 and <= 10_000,
                AddressSessions: { } addressSessions and >= 1 and <= 1_000,
                TenantConcurrent: { } concurrent and >= 1 and <= 1_000,
                TenantPerMinute: { } minute and >= 1 and <= 100_000
            } ||
            WarmupSchedule.TryCreate(input.WarmupCaps) is not { } warmup || input.ExpectedRevision is not (>= 1 and < long.MaxValue))
            return Task.FromResult(DirectOutcome.Invalid);
        return store.SaveSettingsAsync(actor, new(bounce, spf, input.ReturnPathLabel!, probes, blocklists,
            new(destinationSessions, destinationMinute, addressSessions, concurrent, minute), warmup.Caps),
            input.ExpectedRevision.Value, ct);
    }

    public Task<DirectOutcome> EnableAsync(MembershipActor actor, bool? enabled, long? expectedRevision, CancellationToken ct) =>
        enabled is null || expectedRevision is not (>= 1 and < long.MaxValue)
            ? Task.FromResult(DirectOutcome.Invalid)
            : store.EnableAsync(actor, enabled.Value, expectedRevision.Value, ct);

    public Task<DirectOutcome> SaveAddressAsync(MembershipActor actor, DirectAddressInput input, CancellationToken ct)
    {
        var publicAddress = Address(input.PublicAddress);
        // 0.0.0.0: the host is behind a NAT gateway and has no fixed address of its own.
        var local = input.LocalAddress?.Trim() == "0.0.0.0" ? "0.0.0.0" : Address(input.LocalAddress);
        var ehlo = HostName.Normalize(input.EhloName);
        if (input.Id == Guid.Empty || publicAddress is null || local is null || ehlo is null || input.Enabled is null ||
            input.Paused is null || input.StaticConfirmed is null || input.Warmup is null ||
            input.ExpectedRevision is not (>= 0 and < long.MaxValue))
            return Task.FromResult(DirectOutcome.Invalid);
        return store.SaveAddressAsync(actor, new(input.Id, publicAddress, local, ehlo, input.Enabled.Value,
            input.Paused.Value, input.StaticConfirmed.Value, input.Warmup.Value, input.ExpectedRevision.Value), ct);
    }

    public Task<DirectOutcome> RequestPreflightAsync(MembershipActor actor, CancellationToken ct) =>
        store.RequestPreflightAsync(actor, ct);

    public Task<(DirectOutcome Outcome, bool Paused)> PauseAsync(MembershipActor actor, Guid organization, bool? paused,
        CancellationToken ct) => store.PauseAsync(actor, organization, paused, ct);

    private static string? Optional(string? value, out bool valid)
    {
        var name = string.IsNullOrWhiteSpace(value) ? null : HostName.Normalize(value);
        valid = string.IsNullOrWhiteSpace(value) || name is not null;
        return name;
    }

    private static string[]? Names(IReadOnlyList<string?>? values, int minimum)
    {
        if (values is null || values.Count < minimum || values.Count > 5) return null;
        var names = values.Select(HostName.Normalize).ToArray();
        return names.Any(x => x is null) ? null : names.Select(x => x!).Distinct().ToArray();
    }

    // Private addresses are accepted here: the checks of a real installation refuse them.
    private static string? Address(string? value)
    {
        if (!IPAddress.TryParse(value?.Trim(), out var address)) return null;
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        var multicast = address.AddressFamily == AddressFamily.InterNetwork
            ? address.GetAddressBytes()[0] >= 224 : address.IsIPv6Multicast;
        return multicast || IPAddress.IsLoopback(address) || address.Equals(IPAddress.Any) ||
            address.Equals(IPAddress.IPv6Any) || address.IsIPv6LinkLocal ? null : address.ToString();
    }
}
