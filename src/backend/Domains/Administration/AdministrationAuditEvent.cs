namespace Rystem.CommunicationServices.Domains.Administration;

/// <param name="ActorAdministratorId">Null, with the actor's organization, for what the platform did by itself.</param>
public sealed record AdministrationAuditEvent(Guid Id, Guid TenantId, Guid? ActorTenantId,
    Guid? ActorAdministratorId, Guid? TargetAdministratorId, string Action, DateTimeOffset OccurredAt);
