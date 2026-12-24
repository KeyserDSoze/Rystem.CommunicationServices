using Rystem.CommunicationServices.Domains.Administration;

namespace Rystem.CommunicationServices.Business.Administration;

public interface IOrganizationStore
{
    Task<Organization?> FindAsync(Guid tenantId, CancellationToken ct);
    Task<Organization?> CreateAsync(Guid actorTenantId, Guid actorId, long actorVersion,
        string name, Administrator administrator, CancellationToken ct);
}

public enum OrganizationCreationStatus { Success, Invalid, Forbidden, PasswordRejected }
public sealed record OrganizationCreationResult(OrganizationCreationStatus Status, Organization? Organization = null);

public sealed class OrganizationService(IOrganizationStore organizations, IAdministratorPasswordHasher hasher)
{
    public Task<Organization?> FindAsync(Guid tenantId, CancellationToken ct) => organizations.FindAsync(tenantId, ct);

    public async Task<OrganizationCreationResult> CreateAsync(Guid actorTenantId, Guid actorId, long actorVersion,
        string? name, string? username, string? initialPassword, CancellationToken ct)
    {
        name = name?.Trim();
        if (!Organization.IsValidName(name) || !Organization.IsValidUsername(username))
            return new(OrganizationCreationStatus.Invalid);
        if (initialPassword is not { Length: >= 20 and <= 128 } || string.IsNullOrWhiteSpace(initialPassword))
            return new(OrganizationCreationStatus.PasswordRejected);
        var administrator = new Administrator(Guid.NewGuid(), Guid.NewGuid(), username!,
            hasher.Hash(initialPassword), true, 0);
        var created = await organizations.CreateAsync(actorTenantId, actorId, actorVersion, name!, administrator, ct);
        return created is null ? new(OrganizationCreationStatus.Forbidden) : new(OrganizationCreationStatus.Success, created);
    }
}
