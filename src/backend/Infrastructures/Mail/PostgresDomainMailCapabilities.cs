using Npgsql;
using Rystem.CommunicationServices.Business.Mail.Dns;
using Rystem.CommunicationServices.Business.Mail.Mailboxes;
using Rystem.CommunicationServices.Domains.Mail.Dns;
using Rystem.CommunicationServices.Infrastructures.Administration;

namespace Rystem.CommunicationServices.Infrastructures.Mail;

/// <summary>A domain whose receiving was turned on needs its MX record here (008-FR-009). One with mailboxes can
/// name the servers of mail programs in its DNS (009-FR-007).</summary>
/// <param name="autodiscoverHost">The public host that answers Outlook on the usual HTTPS port, or null.</param>
public sealed class PostgresDomainMailCapabilities(TenantDatabase database, MailHostSettings host, MailClientHosts clients,
    string? autodiscoverHost) : IDomainMailCapabilities
{
    public async Task<DomainMailCapabilities> ReadAsync(Guid tenantId, Guid domainId, CancellationToken ct)
    {
        await using var scope = await database.OpenAsync(tenantId, ct);
        await using var command = new NpgsqlCommand("""
            SELECT EXISTS (SELECT 1 FROM mail_inbound_domains WHERE tenant_id = @tenant AND domain_id = @domain AND state > 0),
                EXISTS (SELECT 1 FROM mail_addresses WHERE tenant_id = @tenant AND domain_id = @domain AND released_at IS NULL)
            """, scope.Connection, scope.Transaction);
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("domain", domainId);
        bool inbound, addresses;
        await using (var reader = await command.ExecuteReaderAsync(ct))
        {
            await reader.ReadAsync(ct);
            (inbound, addresses) = (reader.GetBoolean(0), reader.GetBoolean(1));
        }
        var capabilities = inbound ? new DomainMailCapabilities(Inbound: true, InboundHost: host.MxHostName) : DomainMailCapabilities.None;
        return addresses ? capabilities with
        {
            Imap = clients.ImapHostName is not null, ImapHost = clients.ImapHostName,
            Submission = clients.SubmissionHostName is not null, SubmissionHost = clients.SubmissionHostName,
            Autodiscovery = autodiscoverHost is not null, AutodiscoverHost = autodiscoverHost
        } : capabilities;
    }
}
