namespace Rystem.CommunicationServices.Domains.Administration;

public sealed record AdministrationAuditEvent(Guid Id, Guid TenantId, Guid ActorTenantId,
    Guid ActorAdministratorId, Guid? TargetAdministratorId, string Action, DateTimeOffset OccurredAt);
