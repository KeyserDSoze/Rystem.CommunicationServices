using System.Net;
using Rystem.CommunicationServices.Business.Administration;

namespace Rystem.CommunicationServices.Business.Marketplace;

/// <summary>Who Microsoft Entra ID says signed in, identified by tenant and object ID alone.</summary>
/// <param name="MultiFactor">Entra ID asked for a second factor in this sign-in.</param>
public sealed record EntraIdentity(Guid TenantId, Guid ObjectId, bool MultiFactor)
{
    public override string ToString() => "EntraIdentity [redacted]";
}

public interface IEntraClient
{
    string AuthorizationUrl(string state, string nonce, string challenge, string redirectUri);
    /// <returns>Who signed in, or null unless everything about the answer is right.</returns>
    Task<EntraIdentity?> RedeemAsync(string code, string verifier, string nonce, string redirectUri, CancellationToken ct);
}

public sealed record EntraAccount(Guid OrganizationId, Guid AdministratorId, string OrganizationName)
{
    public override string ToString() => "EntraAccount";
}

public interface IEntraAccountStore
{
    /// <summary>The enabled accounts of this identity in active organizations.</summary>
    Task<IReadOnlyList<EntraAccount>> FindAsync(Guid entraTenantId, Guid entraObjectId, CancellationToken ct);
}

public enum EntraStep { SignedIn, SecondFactor, WrongCode, Choose, Unknown, Throttled }

public sealed record EntraOutcome(EntraStep Step, AdminLoginResult? Login = null, Guid? OrganizationId = null)
{
    public override string ToString() => Step.ToString();
}

/// <summary>Which account a proved identity enters (013-AC-07). Nothing is ever linked by name or mail address.</summary>
public sealed class EntraSignInService(IEntraAccountStore accounts, IAdministratorStore administrators,
    AdminSessionService sessions)
{
    public async Task<EntraOutcome> SignInAsync(EntraIdentity identity, Guid? organization, string? code, IPAddress? client,
        string? knownBrowser, CancellationToken ct)
    {
        var found = await accounts.FindAsync(identity.TenantId, identity.ObjectId, ct);
        var account = organization is { } chosen ? found.FirstOrDefault(x => x.OrganizationId == chosen)
            : found.Count == 1 ? found[0] : null;
        if (account is null) return new(organization is null && found.Count > 1 ? EntraStep.Choose : EntraStep.Unknown);
        if (await administrators.FindAsync(account.OrganizationId, account.AdministratorId, ct) is not { IsExternal: true } admin)
            return new(EntraStep.Unknown);
        var login = await sessions.LoginProvedAsync(admin, identity.MultiFactor, client, knownBrowser, code, ct);
        return new(login.Status switch
        {
            LoginStatus.Success => EntraStep.SignedIn,
            LoginStatus.MfaRequired => EntraStep.SecondFactor,
            LoginStatus.MfaInvalid => EntraStep.WrongCode,
            LoginStatus.Throttled => EntraStep.Throttled,
            _ => EntraStep.Unknown
        }, login, account.OrganizationId);
    }

    public Task<IReadOnlyList<EntraAccount>> AccountsAsync(EntraIdentity identity, CancellationToken ct) =>
        accounts.FindAsync(identity.TenantId, identity.ObjectId, ct);
}
