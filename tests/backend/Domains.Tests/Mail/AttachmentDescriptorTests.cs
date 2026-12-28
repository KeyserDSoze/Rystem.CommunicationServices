using System.Security.Cryptography;
using System.Text;
using Rystem.CommunicationServices.Domains.Mail;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Mail;

/// <summary>The digests were computed from the encoding in specs/001-outbound-content/plan.md, not from the code.</summary>
public sealed class AttachmentDescriptorTests
{
    private static string Hash(string content) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(content)));

    private static AttachmentDescriptor? Create(string? name = "report.pdf", string? type = "application/pdf",
        long length = 5, string? sha256 = null) =>
        AttachmentDescriptor.TryCreate(name, type, length, sha256 ?? Hash("first"));

    [Fact]
    public void The_digest_covers_name_type_length_and_content()
    {
        var first = Create("Invoice 1.pdf")!;
        Assert.Equal("d5347bb596d3771901c9c429fdd3e17c81d20af3e024166e11069da1fcf23bb5",
            Convert.ToHexStringLower(first.Digest()));
        var second = Create("r\u00e9sum\u00e9.txt", "text/plain", 11, Hash("second file"))!;
        Assert.Equal("9431b8b43d9edc3ceb8a48d3e36d55a06858ad4057d7bda474448e8e5c2f7d8f",
            Convert.ToHexStringLower(second.Digest()));
        var changed = new[]
        {
            Create("Invoice 2.pdf")!, Create("Invoice 1.pdf", "application/octet-stream")!, Create("Invoice 1.pdf", length: 6)!,
            Create("Invoice 1.pdf", sha256: Hash("other"))!
        };
        Assert.All(changed, x => Assert.NotEqual(first.Digest(), x.Digest()));
    }

    [Fact]
    public void Names_are_normalized_to_nfc_and_never_rewritten_otherwise()
    {
        Assert.Equal("r\u00e9sum\u00e9.txt", Create("re\u0301sume\u0301.txt")!.FileName);
        Assert.Equal("Invoice (final) \u20ac.pdf", Create("Invoice (final) \u20ac.pdf")!.FileName);
        Assert.Equal(".hidden", Create(".hidden")!.FileName);
        Assert.NotNull(Create(new string('a', 251) + ".pdf"));
        Assert.Null(Create(new string('a', 252) + ".pdf"));
        Assert.Null(Create(new string('\u00e9', 128)));
        foreach (var name in new[]
        {
            null, "", ".", "..", "a/b", "a\\b", " leading", "trailing ", "a\u0000b", "a\tb", "a\r\nb", "a\u007fb",
            "a\u0085b", "a\u2028b", "a\u2029b", "a\u061cb", "a\u200eb", "a\u200fb", "a\u202eb", "a\u2066b", "a\u2069b", "\ud800"
        })
            Assert.Null(Create(name));
    }

    [Fact]
    public void Media_types_are_two_tokens_without_parameters()
    {
        Assert.Equal("application/pdf", Create(type: "Application/PDF")!.MediaType);
        Assert.Equal("application/vnd.ms-excel.sheet.macroenabled.12",
            Create(type: "application/vnd.ms-excel.sheet.macroEnabled.12")!.MediaType);
        Assert.NotNull(Create(type: "a/" + new string('b', 127)));
        foreach (var type in new[]
        {
            null, "", "text", "text/", "/plain", "a/b/c", "text/plain; charset=utf-8", "text/plain;", " text/plain",
            "text/pl ain", "te(xt)/plain", "text/pl\u00e9in", "text/plain\r\n", "multipart/mixed", "MULTIPART/alternative",
            "message/rfc822", "Message/partial", "a/" + new string('b', 128), new string('a', 128) + "/b"
        })
            Assert.Null(Create(type: type));
    }

    [Fact]
    public void Length_and_digest_are_bounded()
    {
        Assert.NotNull(Create(length: 1));
        Assert.NotNull(Create(length: 52_428_800));
        Assert.Null(Create(length: 0));
        Assert.Null(Create(length: 52_428_801));
        Assert.Equal(Hash("first"), Create(sha256: Hash("first").ToUpperInvariant())!.Sha256);
        Assert.Null(Create(sha256: ""));
        Assert.Null(Create(sha256: Hash("first")[..63]));
        Assert.Null(Create(sha256: new string('g', 64)));
        Assert.DoesNotContain("report", Create()!.ToString(), StringComparison.Ordinal);
    }
}
