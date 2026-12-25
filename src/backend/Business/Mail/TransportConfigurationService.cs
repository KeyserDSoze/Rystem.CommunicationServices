using System.Net;
using System.Security.Cryptography;
using Rystem.CommunicationServices.Business.Administration;
using Rystem.CommunicationServices.Domains.Mail;

namespace Rystem.CommunicationServices.Business.Mail;

public sealed record RelayInput(string? Host, int? Port, string? Tls, string? Username, string? Password)
{
    public override string ToString() => "RelayInput [redacted]";
}

public sealed record TransportInput(string? Selected, RelayInput? Relay, int? RetryWindowHours, string? ReturnPathMode,
    long? ExpectedRevision)
{
    public override string ToString() => "TransportInput [redacted]";
}

/// <summary>Organization transport choice and platform delivery settings (002-FR-001..007, FR-035).</summary>
public sealed class TransportConfigurationService(ITransportConfigurationStore store, IPlatformDeliveryStore platform,
    IHostResolver resolver, IRelayProbe probe, RelayDestinationRules destinations, ITransportCredentialProtector? protector = null)
{
    public Task<StoredTransport?> ReadAsync(MembershipActor actor, CancellationToken ct) => store.ReadAsync(actor, ct);

    public async Task<TransportOutcome> SaveAsync(MembershipActor actor, TransportInput input, CancellationToken ct)
    {
        if (TransportKinds.Parse(input.Selected) is not { } selected || input.ExpectedRevision is not (>= 0 and < long.MaxValue) ||
            input.RetryWindowHours is not { } hours || !TransportRules.IsValidRetryWindowHours(hours) ||
            ParseReturnPath(input.ReturnPathMode) is not { } returnPath)
            return TransportOutcome.Invalid;
        if (!TransportRules.IsAvailable(returnPath)) return TransportOutcome.ReturnPathUnavailable;

        RelaySettings? settings = null;
        if (input.Relay is not null)
        {
            (var outcome, settings) = await ValidateRelayAsync(RelayOwner.Tenant, input.Relay, destinations.AllowPrivateTenantRelay, ct);
            if (outcome != TransportOutcome.Success) return outcome;
        }
        if (await store.ReadAsync(actor, ct) is not { } current) return TransportOutcome.Forbidden;
        if (current.Revision != input.ExpectedRevision) return TransportOutcome.VersionConflict;
        if (!current.Policy.Allows(selected)) return TransportOutcome.NotAllowed;
        if (selected == TransportKind.TenantRelay && settings is null && current.Relay is null) return TransportOutcome.RelayRequired;
        var (protection, credential) = Protect(actor.TenantId, current.Revision + 1, current.Relay, settings, input.Relay?.Password);
        if (protection != TransportOutcome.Success) return protection;
        return await store.SaveAsync(actor, new(selected, settings is null ? null : Stored(settings), credential, returnPath,
            hours, input.ExpectedRevision.Value), ct);
    }

    public async Task<(TransportOutcome Outcome, RelayTestResult Result)> TestAsync(MembershipActor actor, CancellationToken ct)
    {
        var reserved = await store.ReserveTestAsync(actor, ct);
        if (reserved != TransportOutcome.Success) return (reserved, RelayTestResult.Failed);
        return (TransportOutcome.Success, await ProbeAsync(actor.TenantId, await store.ReadSecretAsync(actor, ct),
            destinations.AllowPrivateTenantRelay, ct));
    }

    public Task<(TransportOutcome Outcome, OrganizationTransportPolicy? Policy)> ReadPolicyAsync(MembershipActor actor,
        Guid organization, CancellationToken ct) => platform.ReadPolicyAsync(actor, organization, ct);

    public async Task<TransportOutcome> SavePolicyAsync(MembershipActor actor, Guid organization,
        IReadOnlyList<string?>? allowed, long? expectedRevision, CancellationToken ct)
    {
        if (allowed is null || expectedRevision is not (>= 0 and < long.MaxValue)) return TransportOutcome.Invalid;
        var kinds = allowed.Select(TransportKinds.Parse).ToArray();
        if (kinds.Any(kind => kind is null) || kinds.Distinct().Count() != kinds.Length) return TransportOutcome.Invalid;
        var outcome = await platform.SavePolicyAsync(actor, organization,
            new(kinds.Contains(TransportKind.PlatformRelay), kinds.Contains(TransportKind.TenantRelay),
                kinds.Contains(TransportKind.Direct)), expectedRevision.Value, ct);
        // Refused only when direct delivery is newly allowed while the platform has it off.
        return outcome == TransportOutcome.NotAllowed ? TransportOutcome.DirectUnavailable : outcome;
    }

    public Task<PlatformRelaySettings?> ReadPlatformRelayAsync(MembershipActor actor, CancellationToken ct) =>
        platform.ReadRelayAsync(actor, ct);

    public async Task<TransportOutcome> SavePlatformRelayAsync(MembershipActor actor, RelayInput relay, string? returnPathMode,
        long? expectedRevision, CancellationToken ct)
    {
        if (expectedRevision is not (>= 0 and < long.MaxValue) || ParseReturnPath(returnPathMode) is not { } returnPath)
            return TransportOutcome.Invalid;
        if (!TransportRules.IsAvailable(returnPath)) return TransportOutcome.ReturnPathUnavailable;
        var (outcome, settings) = await ValidateRelayAsync(RelayOwner.Platform, relay, destinations.AllowPrivatePlatformRelay, ct);
        if (outcome != TransportOutcome.Success) return outcome;
        if (await platform.ReadRelayAsync(actor, ct) is not { } current) return TransportOutcome.Forbidden;
        if (current.Revision != expectedRevision) return TransportOutcome.VersionConflict;
        var (protection, credential) = Protect(RelayCredentialContext.Platform, current.Revision + 1, current.Relay, settings,
            relay.Password);
        if (protection != TransportOutcome.Success) return protection;
        return await platform.SaveRelayAsync(actor, Stored(settings!), credential, returnPath, expectedRevision.Value, ct);
    }

    public async Task<(TransportOutcome Outcome, RelayTestResult Result)> TestPlatformRelayAsync(MembershipActor actor,
        CancellationToken ct)
    {
        var reserved = await platform.ReserveRelayTestAsync(actor, ct);
        if (reserved != TransportOutcome.Success) return (reserved, RelayTestResult.Failed);
        return (TransportOutcome.Success, await ProbeAsync(RelayCredentialContext.Platform,
            await platform.ReadRelaySecretAsync(actor, ct), destinations.AllowPrivatePlatformRelay, ct));
    }

    private async Task<(TransportOutcome, RelaySettings?)> ValidateRelayAsync(RelayOwner owner, RelayInput input,
        bool allowPrivate, CancellationToken ct)
    {
        RelayTlsMode? tls = input.Tls switch { "starttls" => RelayTlsMode.StartTls, "implicit" => RelayTlsMode.ImplicitTls, _ => null };
        var settings = RelaySettings.TryCreate(owner, input.Host, input.Port, tls, input.Username, allowPrivate, out var error);
        if (settings is null)
            return (error switch
            {
                RelaySettingsError.Host => TransportOutcome.HostInvalid,
                RelaySettingsError.Address => TransportOutcome.AddressNotAllowed,
                RelaySettingsError.Port => TransportOutcome.PortNotAllowed,
                _ => TransportOutcome.Invalid
            }, null);
        if (input.Password is not null && !RelaySettings.IsValidPassword(input.Password)) return (TransportOutcome.Invalid, null);
        // A name that does not resolve yet is accepted: every connection checks the addresses again.
        if (!allowPrivate && !IPAddress.TryParse(settings.Host, out _) &&
            (await resolver.ResolveAsync(settings.Host, ct)).Any(address => !PublicAddressPolicy.IsPublic(address)))
            return (TransportOutcome.AddressNotAllowed, null);
        return (TransportOutcome.Success, settings);
    }

    // A saved password stays only with the destination and user it was entered for.
    private (TransportOutcome, ProtectedCredential?) Protect(Guid owner, long revision, StoredRelay? saved,
        RelaySettings? relay, string? password)
    {
        if (relay is null) return (TransportOutcome.Success, null);
        if (password is null)
            return (saved == Stored(relay) ? TransportOutcome.Success : TransportOutcome.PasswordRequired, null);
        if (protector is null) return (TransportOutcome.FeatureDisabled, null);
        return (TransportOutcome.Success, protector.Protect(
            new(owner, revision, relay.Host, relay.Port, relay.Tls, relay.Username), password));
    }

    private async Task<RelayTestResult> ProbeAsync(Guid owner, StoredRelaySecret? secret, bool allowPrivate, CancellationToken ct)
    {
        if (secret is null) return RelayTestResult.NotConfigured;
        if (protector is null) return RelayTestResult.Failed;
        string password;
        try
        {
            password = protector.Unprotect(new(owner, secret.CredentialRevision, secret.Relay.Host, secret.Relay.Port,
                secret.Relay.Tls, secret.Relay.Username), secret.Credential);
        }
        catch (CryptographicException) { return RelayTestResult.Failed; }
        return await probe.TestAsync(secret.Relay, password, allowPrivate, ct);
    }

    private static ReturnPathMode? ParseReturnPath(string? value) => value switch
    {
        null or "sender" => ReturnPathMode.Sender,
        "aligned" => ReturnPathMode.Aligned,
        _ => null
    };

    private static StoredRelay Stored(RelaySettings relay) => new(relay.Host, relay.Port, relay.Tls, relay.Username);
}
