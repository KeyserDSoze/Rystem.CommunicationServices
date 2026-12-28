using MimeKit;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Business.Mail;

namespace Rystem.CommunicationServices.Infrastructures.Email;

/// <summary>Signs one message at a time: the signer refuses work while busy, and a dispatcher or delivery host runs
/// several attempts at once.</summary>
public sealed class QueuedSigner(CurrentDkimSigner signer) : IOutboxDkimSigner, IDisposable
{
    private readonly SemaphoreSlim turn = new(1, 1);

    public async Task<SignedOutboundEmail?> SignAsync(OutboxLease lease, OutboundEmail unsignedEmail, CancellationToken ct)
    {
        await turn.WaitAsync(ct);
        try { return await signer.SignAsync(lease, unsignedEmail, ct); }
        finally { turn.Release(); }
    }

    public async Task<bool> CanSignAsync(SigningSample sample, CancellationToken ct)
    {
        var from = "preflight@" + sample.DomainName;
        using var message = new MimeMessage();
        message.From.Add(new MailboxAddress(string.Empty, from));
        message.To.Add(new MailboxAddress(string.Empty, from));
        message.Subject = "Preflight";
        message.Body = new TextPart("plain") { Text = "Preflight" };
        using var bytes = new MemoryStream();
        await message.WriteToAsync(bytes, ct);
        await turn.WaitAsync(ct);
        try { return await signer.TrySignAsync(sample.TenantId, sample.DomainId, from, bytes.ToArray(), ct) is not null; }
        finally { turn.Release(); }
    }

    public void Dispose() => turn.Dispose();
}
