using Rystem.CommunicationServices.Business.Mail;
using Rystem.CommunicationServices.Domains.Mail.Mailboxes;

namespace Rystem.CommunicationServices.Infrastructures.Mail;

internal sealed record StoredNotice(ContentReference Content, string Metadata);

/// <summary>Writes the message of a notice; nothing is visible to the user until it is delivered.</summary>
internal static class NoticeContent
{
    /// <returns>Null when the content store cannot take it.</returns>
    public static async Task<StoredNotice?> WriteAsync(IContentStore content, Guid tenantId, Guid id, AccessNotice notice,
        string address, CancellationToken ct)
    {
        using var message = AccessNoticeMessage.Create(notice, address);
        try
        {
            var reference = await content.PutAsync(new(tenantId, id), message, AccessNoticeMessage.MaximumBytes, ct);
            message.Position = 0;
            return new(reference, (await MailMetadata.ReadAsync(message, ct)).ToJson());
        }
        catch (ContentUnavailableException) { return null; }
    }
}
