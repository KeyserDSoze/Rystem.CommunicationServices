namespace Rystem.CommunicationServices.Domains.Administration;

public sealed record OrganizationStatus(Guid Id, string Name, DateTimeOffset CreatedAt, bool Active);
