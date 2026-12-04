namespace Rystem.CommunicationServices.Domains.Administration;

public sealed record Administrator(Guid TenantId, Guid Id, string Username, string PasswordHash,
    bool MustChangePassword, long Version)
{
    public override string ToString() => $"Administrator {Id} (tenant {TenantId})";
}
