using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using Rystem.CommunicationServices.Domains.Mail;

namespace Rystem.CommunicationServices.Domains.Email;

/// <summary>What the content filter saw of a message about to be accepted (015).</summary>
public enum ContentCheck { None, Judged, NotJudged }

/// <summary>An upload as a message refers to it. The descriptor is null once its file name has been erased; the digest
/// stays, so a repeat is still recognized (001-FR-006).</summary>
public sealed record SubmissionAttachment(Guid UploadId, byte[] DescriptorDigest, AttachmentDescriptor? Descriptor)
{
    public override string ToString() => "SubmissionAttachment [redacted]";
}

/// <summary>Validated immutable email content; not a transport permit or persistent idempotency record.</summary>
public sealed class EmailSubmission
{
    public const int MaximumRecipients = 20;
    public const int MaximumReplyTo = 5;
    public const int MaximumAttachments = AttachmentPolicy.CeilingAttachments;
    public const int MaximumSubjectBytes = 200;
    public const int MaximumBodyBytes = 32 * 1024;
    public const int MaximumIdempotencyKeyLength = 128;
    public const string FingerprintVersion = "rystem.email.submission.v1";
    public const string HtmlFingerprintVersion = "rystem.email.submission.v2";
    public const string AddressedFingerprintVersion = "rystem.email.submission.v3";
    public const string UnsubscribeFingerprintVersion = "rystem.email.submission.v5";
    private static readonly UTF8Encoding StrictUtf8 = new(false,true);
    private byte[] fingerprint;

    private EmailSubmission(Guid senderId,string from,string[] recipients,string[] cc,string[] bcc,string[] replyTo,
        string subject,string? textBody,string? htmlBody,string idempotencyKey,UnsubscribeRequest? unsubscribe)
    {
        Unsubscribe=unsubscribe;
        UnsubscribeUrl=unsubscribe?.Url;
        SenderId=senderId;
        From=from;
        Recipients=Array.AsReadOnly(recipients);
        Cc=Array.AsReadOnly(cc);
        Bcc=Array.AsReadOnly(bcc);
        ReplyTo=Array.AsReadOnly(replyTo);
        EnvelopeRecipients=Array.AsReadOnly<string>([..recipients,..cc,..bcc]);
        Subject=subject;
        TextBody=textBody;
        HtmlBody=htmlBody;
        IdempotencyKey=idempotencyKey;
        fingerprint=ComputeFingerprint();
    }

    private EmailSubmission(EmailSubmission source,string link)
    {
        (SenderId,From,Recipients,Cc,Bcc,ReplyTo,EnvelopeRecipients,Subject,TextBody,HtmlBody,IdempotencyKey,Unsubscribe,fingerprint)=
            (source.SenderId,source.From,source.Recipients,source.Cc,source.Bcc,source.ReplyTo,source.EnvelopeRecipients,
                source.Subject,source.TextBody,source.HtmlBody,source.IdempotencyKey,source.Unsubscribe,source.fingerprint);
        Attachments=source.Attachments;
        UnsubscribeUrl=link;
    }

    private EmailSubmission(Guid senderId,string from,string[] to,string[] cc,string[] bcc,string idempotencyKey,byte[] content)
    {
        SenderId=senderId;
        From=from;
        Recipients=Array.AsReadOnly(to);
        Cc=Array.AsReadOnly(cc);
        Bcc=Array.AsReadOnly(bcc);
        ReplyTo=Array.AsReadOnly(Array.Empty<string>());
        EnvelopeRecipients=Array.AsReadOnly<string>([..to,..cc,..bcc]);
        Subject=string.Empty;
        IdempotencyKey=idempotencyKey;
        fingerprint=(byte[])content.Clone();
        IsStored=true;
    }

    /// <summary>A message a mail client submitted: it is the stored MIME, known here by its addresses and SHA-256.</summary>
    [JsonIgnore] public bool IsStored { get; }

    public Guid SenderId { get; }
    [JsonIgnore] public string From { get; }
    [JsonIgnore] public IReadOnlyList<string> Recipients { get; }
    [JsonIgnore] public IReadOnlyList<string> Cc { get; }
    [JsonIgnore] public IReadOnlyList<string> Bcc { get; }
    [JsonIgnore] public IReadOnlyList<string> ReplyTo { get; }
    /// <summary>Every transport recipient, in To, Cc, Bcc order.</summary>
    [JsonIgnore] public IReadOnlyList<string> EnvelopeRecipients { get; }
    [JsonIgnore] public string Subject { get; }
    [JsonIgnore] public string? TextBody { get; }
    [JsonIgnore] public string? HtmlBody { get; }
    /// <summary>The unsubscribe option of the request, or null when it has none.</summary>
    [JsonIgnore] public UnsubscribeRequest? Unsubscribe { get; }
    /// <summary>The HTTPS URL of the headers: the caller's, or the hosted link once it is issued.</summary>
    [JsonIgnore] public string? UnsubscribeUrl { get; }
    [JsonIgnore] public int FingerprintVersionNumber => IsStored?4:Unsubscribe is not null?5
        :Cc.Count+Bcc.Count+ReplyTo.Count+Attachments.Count>0?3:HtmlBody is null?1:2;
    [JsonIgnore] public string IdempotencyKey { get; }
    public byte[] CopyFingerprint() => (byte[])fingerprint.Clone();
    public override string ToString() => "EmailSubmission [redacted]";

    /// <summary>The sender's name as the content filter is shown it. It is not part of what the caller sent.</summary>
    [JsonIgnore] public string? SenderName { get; private set; }
    /// <summary>Judged: it is queued only under that name. NotJudged: no filter could be reached, and it is counted.</summary>
    [JsonIgnore] public ContentCheck ContentCheck { get; private set; }

    /// <summary>In the order the message carries them.</summary>
    [JsonIgnore] public IReadOnlyList<SubmissionAttachment> Attachments { get; private set; } = [];

    /// <summary>Null unless they are at most twenty different uploads with a digest each.</summary>
    public EmailSubmission? WithAttachments(IReadOnlyList<SubmissionAttachment> attachments)
    {
        if (IsStored || attachments is null || attachments.Count>MaximumAttachments ||
            attachments.Any(x=>x is null || x.UploadId==Guid.Empty || x.DescriptorDigest is not { Length: 32 }) ||
            attachments.Select(x=>x.UploadId).Distinct().Count()!=attachments.Count) return null;
        var copy=(EmailSubmission)MemberwiseClone();
        copy.Attachments=Array.AsReadOnly(attachments.Select(x=>x with {DescriptorDigest=(byte[])x.DescriptorDigest.Clone()}).ToArray());
        copy.fingerprint=copy.ComputeFingerprint();
        return copy;
    }

    public EmailSubmission WithSenderName(string? name)
    {
        var copy=(EmailSubmission)MemberwiseClone();
        copy.SenderName=name;
        return copy;
    }

    public EmailSubmission Checked(ContentCheck check)
    {
        var copy=(EmailSubmission)MemberwiseClone();
        copy.ContentCheck=check;
        return copy;
    }

    /// <summary>The server-issued link of a hosted option. It is not part of what the caller sent, so not of the fingerprint.</summary>
    public EmailSubmission WithUnsubscribeLink(string url) =>
        Unsubscribe?.Mode==UnsubscribeMode.Hosted?new(this,url):this;

    public static EmailSubmission? TryCreate(Guid senderId,string? from,IReadOnlyCollection<string?>? recipients,
        string? subject,string? textBody,string? idempotencyKey)
        => TryCreate(senderId,from,recipients,subject,textBody,null,idempotencyKey);

    public static EmailSubmission? TryCreate(Guid senderId,string? from,IReadOnlyCollection<string?>? recipients,
        string? subject,string? textBody,string? htmlBody,string? idempotencyKey,
        IReadOnlyCollection<string?>? cc=null,IReadOnlyCollection<string?>? bcc=null,IReadOnlyCollection<string?>? replyTo=null,
        UnsubscribeRequest? unsubscribe=null)
    {
        if (senderId==Guid.Empty || SenderAddress.Normalize(from) is not { } normalizedFrom ||
            recipients is null || recipients.Count is < 1 or > MaximumRecipients ||
            !IsValidIdempotencyKey(idempotencyKey) ||
            string.IsNullOrWhiteSpace(subject) || subject.Length>MaximumSubjectBytes ||
            subject.Any(c=>char.IsControl(c) || c is '\u2028' or '\u2029') ||
            !TryNormalizeBody(textBody,out var normalizedText) ||
            !TryNormalizeBody(htmlBody,out var normalizedHtml) ||
            normalizedText is null && normalizedHtml is null) return null;
        try { if (StrictUtf8.GetByteCount(subject)>MaximumSubjectBytes) return null; }
        catch (EncoderFallbackException) { return null; }

        var seen=new HashSet<string>(StringComparer.Ordinal);
        if (!TryNormalizeAddresses(recipients,seen,MaximumRecipients,out var to) ||
            !TryNormalizeAddresses(cc,seen,MaximumRecipients,out var normalizedCc) ||
            !TryNormalizeAddresses(bcc,seen,MaximumRecipients,out var normalizedBcc) ||
            !TryNormalizeAddresses(replyTo,new(StringComparer.Ordinal),MaximumReplyTo,out var normalizedReplyTo) ||
            to.Length==0 || seen.Count>MaximumRecipients) return null;
        // A hosted link identifies the one recipient who may use it.
        if (unsubscribe?.Mode==UnsubscribeMode.Hosted && seen.Count!=1) return null;
        return new(senderId,normalizedFrom,to,normalizedCc,normalizedBcc,normalizedReplyTo,subject,normalizedText,
            normalizedHtml,idempotencyKey!,unsubscribe);
    }

    /// <summary>Unlike a composed message, a stored one may name nobody: every recipient is then a blind copy.</summary>
    public static EmailSubmission? TryCreateStored(Guid senderId,string? from,IReadOnlyCollection<string?> to,
        IReadOnlyCollection<string?> cc,IReadOnlyCollection<string?> bcc,string idempotencyKey,byte[] contentSha256)
    {
        var seen=new HashSet<string>(StringComparer.Ordinal);
        if (senderId==Guid.Empty || SenderAddress.Normalize(from) is not { } normalizedFrom ||
            !IsValidIdempotencyKey(idempotencyKey) || contentSha256 is not { Length: 32 } ||
            !TryNormalizeAddresses(to,seen,MaximumRecipients,out var normalizedTo) ||
            !TryNormalizeAddresses(cc,seen,MaximumRecipients,out var normalizedCc) ||
            !TryNormalizeAddresses(bcc,seen,MaximumRecipients,out var normalizedBcc) ||
            seen.Count is < 1 or > MaximumRecipients) return null;
        return new(senderId,normalizedFrom,normalizedTo,normalizedCc,normalizedBcc,idempotencyKey,contentSha256);
    }

    private static bool TryNormalizeAddresses(IReadOnlyCollection<string?>? values,HashSet<string> seen,int maximum,
        out string[] normalized)
    {
        normalized=[];
        if (values is null) return true;
        if (values.Count>maximum) return false;
        var result=new List<string>(values.Count);
        foreach (var value in values)
        {
            var address=SenderAddress.Normalize(value);
            if (address is null || !seen.Add(address)) return false;
            result.Add(address);
        }
        normalized=result.ToArray();
        return true;
    }

    public static bool IsValidIdempotencyKey(string? value) =>
        value is { Length: >=1 and <=MaximumIdempotencyKeyLength } &&
        value.All(c=>char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');

    // Version + length-prefixed UTF-8 fields, and address counts as unsigned big-endian uint32.
    // v3 adds the role lists, a presence byte before each body and the attachment digests behind their count.
    // Idempotency key and authenticated tenant/key scope belong to the persistent uniqueness constraint.
    private byte[] ComputeFingerprint()
    {
        using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var version=FingerprintVersionNumber;
        AppendString(hash,version switch {1=>FingerprintVersion,2=>HtmlFingerprintVersion,
            5=>UnsubscribeFingerprintVersion,_=>AddressedFingerprintVersion});
        AppendString(hash,SenderId.ToString("N"));
        AppendString(hash,From);
        AppendAddresses(hash,Recipients);
        if (version is 3 or 5)
        {
            AppendAddresses(hash,Cc);
            AppendAddresses(hash,Bcc);
            AppendAddresses(hash,ReplyTo);
        }
        AppendString(hash,Subject);
        if (version==1)
            AppendString(hash,TextBody!);
        else if (version==2)
        {
            AppendString(hash,TextBody ?? string.Empty);
            AppendString(hash,HtmlBody!);
        }
        else
        {
            foreach (var body in new[] {TextBody,HtmlBody})
            {
                hash.AppendData([body is null?(byte)0:(byte)1]);
                AppendString(hash,body ?? string.Empty);
            }
            AppendLength(hash,Attachments.Count);
            foreach (var attachment in Attachments) hash.AppendData(attachment.DescriptorDigest);
        }
        if (Unsubscribe is { } unsubscribe)
        {
            AppendString(hash,unsubscribe.ModeName);
            AppendString(hash,unsubscribe.Url ?? string.Empty);
            AppendString(hash,unsubscribe.Mailto ?? string.Empty);
        }
        return hash.GetHashAndReset();
    }

    private static void AppendAddresses(IncrementalHash hash,IReadOnlyList<string> addresses)
    {
        AppendLength(hash,addresses.Count);
        foreach (var address in addresses) AppendString(hash,address);
    }

    private static bool TryNormalizeBody(string? body,out string? normalized)
    {
        normalized=null;
        if (string.IsNullOrEmpty(body)) return true;
        if (body.Length>MaximumBodyBytes*2) return false;
        var value=body.Replace("\r\n","\n",StringComparison.Ordinal);
        if (value.Length>MaximumBodyBytes || value.Any(c=>char.IsControl(c) && c is not ('\n' or '\t')))
            return false;
        try
        {
            if (StrictUtf8.GetByteCount(value)>MaximumBodyBytes) return false;
        }
        catch (EncoderFallbackException) { return false; }
        normalized=value;
        return true;
    }

    private static void AppendString(IncrementalHash hash,string value)
    {
        var bytes=StrictUtf8.GetBytes(value);
        try
        {
            AppendLength(hash,bytes.Length);
            hash.AppendData(bytes);
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private static void AppendLength(IncrementalHash hash,int length)
    {
        Span<byte> size=stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(size,(uint)length);
        hash.AppendData(size);
    }
}
