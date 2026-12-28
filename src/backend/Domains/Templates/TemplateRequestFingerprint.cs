using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Rystem.CommunicationServices.Domains.Email;

namespace Rystem.CommunicationServices.Domains.Templates;

/// <summary>Identifies what a templated request asked for, not what it rendered, so a replay can be recognized
/// without reading the template. The encoding is fixed by specs/011-email-templates/plan.md.</summary>
public static class TemplateRequestFingerprint
{
    public const string Version = "rystem.email.template-request.v1";
    public const string UnsubscribeVersion = "rystem.email.template-request.v2";
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public static byte[] Compute(EmailSubmission envelope, Guid templateId, int? requestedVersion,
        TemplateVariables variables)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Text(hash, envelope.Unsubscribe is null ? Version : UnsubscribeVersion);
        Text(hash, envelope.SenderId.ToString("N"));
        Text(hash, envelope.From);
        foreach (var list in new[] { envelope.Recipients, envelope.Cc, envelope.Bcc, envelope.ReplyTo })
        {
            Number(hash, list.Count);
            foreach (var address in list) Text(hash, address);
        }
        Text(hash, templateId.ToString("N"));
        Number(hash, requestedVersion ?? 0);
        Text(hash, "");     // requested locale, 011-US-05
        Value(hash, variables.Root);
        // Attachment descriptors, feature 001: none leaves the request as it was before they existed.
        Number(hash, envelope.Attachments.Count);
        foreach (var attachment in envelope.Attachments) hash.AppendData(attachment.DescriptorDigest);
        if (envelope.Unsubscribe is { } unsubscribe)
        {
            Text(hash, unsubscribe.ModeName);
            Text(hash, unsubscribe.Url ?? "");
            Text(hash, unsubscribe.Mailto ?? "");
        }
        return hash.GetHashAndReset();
    }

    private static void Value(IncrementalHash hash, TemplateValue value)
    {
        switch (value.Kind)
        {
            case TemplateValueKind.Null:
                hash.AppendData([0]);
                break;
            case TemplateValueKind.Boolean:
                hash.AppendData([value.AsBoolean ? (byte)2 : (byte)1]);
                break;
            case TemplateValueKind.Integer:
                Span<byte> number = stackalloc byte[9];
                number[0] = 3;
                BinaryPrimitives.WriteInt64BigEndian(number[1..], value.AsInteger);
                hash.AppendData(number);
                break;
            case TemplateValueKind.String:
                hash.AppendData([4]);
                Text(hash, value.AsString.Replace("\r\n", "\n", StringComparison.Ordinal));
                break;
            case TemplateValueKind.List:
                hash.AppendData([5]);
                Number(hash, value.Items.Count);
                foreach (var item in value.Items) Value(hash, item);
                break;
            default:
                hash.AppendData([6]);
                Number(hash, value.Members.Count);
                // Ordinal UTF-8 byte order, which differs from UTF-16 order beyond the basic plane.
                var members = value.Members.Select(x => (Name: StrictUtf8.GetBytes(x.Key), x.Value)).ToList();
                members.Sort((a, b) => a.Name.AsSpan().SequenceCompareTo(b.Name));
                foreach (var (name, member) in members)
                {
                    Bytes(hash, name);
                    Value(hash, member);
                }
                break;
        }
    }

    private static void Text(IncrementalHash hash, string value) => Bytes(hash, StrictUtf8.GetBytes(value));

    private static void Bytes(IncrementalHash hash, byte[] value)
    {
        Number(hash, value.Length);
        hash.AppendData(value);
    }

    private static void Number(IncrementalHash hash, int value)
    {
        Span<byte> bytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, (uint)value);
        hash.AppendData(bytes);
    }
}
