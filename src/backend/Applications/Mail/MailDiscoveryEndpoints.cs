using Rystem.CommunicationServices.Business.Mail.Mailboxes;
using Rystem.CommunicationServices.Business.Mail.Users;
using Rystem.CommunicationServices.Domains.Mail.Discovery;
using Rystem.CommunicationServices.Domains.Mail.Mailboxes;

namespace Rystem.CommunicationServices.Applications.Mail;

/// <summary>Automatic settings for mail programs (009-FR-027), served beside the mail settings page without any
/// sign-in: what is answered depends on the domain alone, so it says nothing about any account.</summary>
public static class MailDiscoveryEndpoints
{
    private const string Xml = "text/xml; charset=utf-8";

    public static void MapMailDiscoveryEndpoints(this WebApplication app)
    {
        app.MapGet("/.well-known/autoconfig/mail/config-v1.1.xml", Autoconfig).AllowAnonymous();
        app.MapGet("/mail/config-v1.1.xml", Autoconfig).AllowAnonymous();
        app.MapPost("/autodiscover/autodiscover.xml", Autodiscover).AllowAnonymous();
    }

    private static async Task<ClientServers?> ServersAsync(string? address, IMailUserStore store, MailClientHosts hosts,
        CancellationToken ct) =>
        (hosts.ImapHostName is not null || hosts.SubmissionHostName is not null) &&
        RecipientAddress.TryParse(address ?? "") is { } parsed && await store.DiscoveryAsync(parsed.Domain, ct)
            ? new(hosts.ImapHostName, hosts.SubmissionHostName) : null;

    private static async Task<IResult> Autoconfig(HttpContext http, IMailUserStore store, MailClientHosts hosts,
        CancellationToken ct)
    {
        var address = http.Request.Query["emailaddress"].ToString();
        return await ServersAsync(address, store, hosts, ct) is { } servers
            ? Results.Text(ClientDiscovery.Autoconfig(RecipientAddress.TryParse(address)!.Domain, servers), Xml)
            : Results.NotFound();
    }

    private static async Task<IResult> Autodiscover(HttpContext http, IMailUserStore store, MailClientHosts hosts,
        CancellationToken ct)
    {
        // Read to the limit and no further: nothing here is worth a large request.
        var body = new byte[ClientDiscovery.MaximumRequestBytes + 1];
        var length = await http.Request.Body.ReadAtLeastAsync(body, body.Length, throwOnEndOfStream: false, ct);
        if (length > ClientDiscovery.MaximumRequestBytes) return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
        var address = ClientDiscovery.RequestedAddress(body[..length]);
        return Results.Text(await ServersAsync(address, store, hosts, ct) is { } servers
            ? ClientDiscovery.Autodiscover(address!, servers) : ClientDiscovery.AutodiscoverError(), Xml);
    }
}
