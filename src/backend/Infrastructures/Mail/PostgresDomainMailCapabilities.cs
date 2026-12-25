using Npgsql;
using Rystem.CommunicationServices.Business.Mail.Dns;
using Rystem.CommunicationServices.Business.Mail.Mailboxes;
using Rystem.CommunicationServices.Domains.Mail.Dns;
using Rystem.CommunicationServices.Infrastructures.Administration;

namespace Rystem.CommunicationServices.Infrastructures.Mail;

/// <summary>A domain whose receiving was turned on needs its MX record here (008-FR-009).</summary>
public sealed class PostgresDomainMailCapabilities(TenantDatabase database, MailHostSettings host) : IDomainMailCapabilities
{
    public async Task<DomainMailCapabilities> ReadAsync(Guid tenantId, Guid domainId, CancellationToken ct)
    {
        await using var scope = await database.OpenAsync(tenantId, ct);
        await using var command = new NpgsqlCommand(
            "SELECT state > 0 FROM mail_inbound_domains WHERE tenant_id = @tenant AND domain_id = @domain",
            scope.Connection, scope.Transaction);
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("domain", domainId);
        return await command.ExecuteScalarAsync(ct) is true
            ? new(Inbound: true, InboundHost: host.MxHostName) : DomainMailCapabilities.None;
    }
}
