using System.Security.Cryptography;
using Rystem.CommunicationServices.Domains.Email;
using Rystem.CommunicationServices.Domains.Mail;
using Rystem.CommunicationServices.Domains.Templates;
using Xunit;

namespace Rystem.CommunicationServices.Domains.Tests;

/// <summary>The expected digests were computed from the encoding in specs/011-email-templates/plan.md, not from the code.</summary>
public sealed class TemplateRequestFingerprintTests
{
    private static readonly Guid Sender = Guid.Parse("11111111-2222-3333-4444-555555555555");
    private static readonly Guid Template = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");

    private static EmailSubmission Envelope(string[]? to = null, string[]? cc = null, string[]? bcc = null,
        string[]? replyTo = null, string key = "k") => EmailSubmission.TryCreate(Sender, "news@mail.example.test",
        to ?? ["ada@example.org"], "s", "t", null, key, cc, bcc, replyTo)!;

    private static TemplateVariables Variables(params (string Name, TemplateValue Value)[] members) =>
        TemplateVariables.TryCreate(Object(members))!;

    private static TemplateValue Object(params (string Name, TemplateValue Value)[] members) =>
        TemplateValue.Object(members.Select(x => KeyValuePair.Create(x.Name, x.Value)).ToArray());

    private static string Digest(EmailSubmission envelope, Guid template, int? version, TemplateVariables variables) =>
        Convert.ToHexStringLower(TemplateRequestFingerprint.Compute(envelope, template, version, variables));

    [Fact]
    public void A_request_with_unsubscribe_uses_version_2_with_the_option()
    {
        var envelope = EmailSubmission.TryCreate(Sender, "news@mail.example.test", ["ada@example.org"], "s", "t", null, "k",
            unsubscribe: UnsubscribeRequest.TryCreate("custom", "https://lists.example.com/u", null))!;
        Assert.Equal("d4e9ea6cd4305e6ac4e260e6d9f2a8897d3637d9bef75ffb4dda98e748ec940d",
            Digest(envelope, Template, null, TemplateVariables.Empty));
        // The link a hosted option is given later changes nothing.
        var hosted = EmailSubmission.TryCreate(Sender, "news@mail.example.test", ["ada@example.org"], "s", "t", null, "k",
            unsubscribe: UnsubscribeRequest.TryCreate("hosted", null, null))!;
        Assert.Equal(Digest(hosted, Template, null, TemplateVariables.Empty),
            Digest(hosted.WithUnsubscribeLink("https://mail.example.test/x"), Template, null, TemplateVariables.Empty));
    }

    [Fact]
    public void Attachments_are_part_of_what_the_request_asked_for()
    {
        var content = "first"u8.ToArray();
        var descriptor = AttachmentDescriptor.TryCreate("Invoice 1.pdf", "application/pdf", content.Length,
            Convert.ToHexStringLower(SHA256.HashData(content)))!;
        var attached = Envelope().WithAttachments([new(Guid.NewGuid(), descriptor.Digest(), descriptor)])!;
        Assert.Equal("0bdbf16800c5c6d221857aa89e4b5fbf2df6ad18e182e01327fd98b9448b5a45",
            Digest(attached, Template, null, TemplateVariables.Empty));
    }

    [Fact]
    public void The_smallest_request_has_the_pinned_digest() =>
        Assert.Equal("2bfa3fa8985146ab336ed7173e47fcbdb633b1e5df0718706535b80f4227697c",
            Digest(Envelope(), Template, null, TemplateVariables.Empty));

    [Fact]
    public void Every_member_and_value_type_has_the_pinned_encoding_with_names_in_utf8_byte_order()
    {
        var variables = Variables(
            ("\U0001F600", TemplateValue.Integer(2)), ("z", TemplateValue.Null), ("f", TemplateValue.Boolean(false)),
            ("t", TemplateValue.Boolean(true)), ("n", TemplateValue.Integer(-42)),
            ("s", TemplateValue.String("line\r\nnext è")),
            ("l", TemplateValue.List([TemplateValue.Integer(1), TemplateValue.String("2")])),
            ("o", Object(("b", TemplateValue.Integer(1)), ("a", TemplateValue.Integer(2)))),
            ("\ue000", TemplateValue.Integer(1)));
        var envelope = Envelope(["ada@example.org", "bo@example.org"], ["cc@example.org"], ["bcc@example.org"],
            ["reply@example.org"]);
        Assert.Equal("11d9face63ea84d1753a98b1e784996dde6d16ea940ed4d6570743aa116b277b",
            Digest(envelope, Template, 3, variables));
    }

    [Fact]
    public void Member_order_and_the_idempotency_key_do_not_matter()
    {
        var first = Variables(("a", TemplateValue.Integer(1)), ("b", Object(("c", TemplateValue.Null), ("d", TemplateValue.Null))));
        var second = Variables(("b", Object(("d", TemplateValue.Null), ("c", TemplateValue.Null))), ("a", TemplateValue.Integer(1)));
        Assert.Equal(64, Digest(Envelope(), Template, null, first).Length);
        Assert.Equal(Digest(Envelope(), Template, null, first), Digest(Envelope(key: "other"), Template, null, second));
    }

    [Fact]
    public void List_order_recipients_roles_template_version_and_value_types_all_matter()
    {
        static TemplateVariables List(params int[] values) =>
            Variables(("l", TemplateValue.List(values.Select(x => TemplateValue.Integer(x)).ToArray())));
        var two = new[] { "a@example.org", "b@example.org" };
        var digests = new[]
        {
            Digest(Envelope(), Template, null, TemplateVariables.Empty),
            Digest(Envelope(), Template, 1, TemplateVariables.Empty),
            Digest(Envelope(), Template, 2, TemplateVariables.Empty),
            Digest(Envelope(), Guid.NewGuid(), null, TemplateVariables.Empty),
            Digest(Envelope(two), Template, null, TemplateVariables.Empty),
            Digest(Envelope(two.Reverse().ToArray()), Template, null, TemplateVariables.Empty),
            Digest(Envelope(["a@example.org"], ["b@example.org"]), Template, null, TemplateVariables.Empty),
            Digest(Envelope(["a@example.org"], bcc: ["b@example.org"]), Template, null, TemplateVariables.Empty),
            Digest(Envelope(replyTo: ["r@example.org"]), Template, null, TemplateVariables.Empty),
            Digest(Envelope(), Template, null, List(1, 2)),
            Digest(Envelope(), Template, null, List(2, 1)),
            Digest(Envelope(), Template, null, Variables(("a", TemplateValue.Null))),
            Digest(Envelope(), Template, null, Variables(("a", TemplateValue.String("")))),
            Digest(Envelope(), Template, null, Variables(("a", TemplateValue.String("1")))),
            Digest(Envelope(), Template, null, Variables(("a", TemplateValue.Integer(1)))),
            Digest(Envelope(), Template, null, Variables(("a", TemplateValue.Boolean(true))))
        };
        Assert.All(digests, x => Assert.Equal(64, x.Length));
        Assert.Equal(digests.Length, digests.Distinct().Count());
    }
}
