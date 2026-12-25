using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Business.Mail;

namespace Rystem.CommunicationServices.Infrastructures.Mail;

/// <summary>The stored message of a claimed unit: its reference from the delivery role, its bytes from the content
/// store, which verifies them.</summary>
public sealed class PostgresSubmittedContentReader(PostgresDeliveryStore store, IContentStore? content) : ISubmittedContentReader
{
    public async Task<SubmittedContent> ReadAsync(DeliveryReference reference, CancellationToken ct)
    {
        if (content is null || await store.ContentAsync(reference, ct) is not { } found ||
            found.Length is < 1 or > OutboundEmail.MaximumStoredMimeBytes) return new(null);
        var bytes = new byte[found.Length];
        try
        {
            await using var stream = await content.OpenReadAsync(found, 0, ct);
            await stream.ReadExactlyAsync(bytes, ct);
            // The end of the stream is where its length and digest are verified.
            if (await stream.ReadAsync(new byte[1], ct) != 0) return new(null, "content_unreadable");
        }
        catch (Exception ex) when (ex is ContentIntegrityException or EndOfStreamException) { return new(null, "content_unreadable"); }
        catch (Exception ex) when (ex is ContentUnavailableException or IOException or UnauthorizedAccessException) { return new(null); }
        return new(bytes);
    }
}
