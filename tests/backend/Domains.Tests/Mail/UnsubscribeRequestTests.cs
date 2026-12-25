using Rystem.CommunicationServices.Domains.Email;
using Rystem.CommunicationServices.Domains.Mail;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Mail;

/// <summary>The normalization table of the unsubscribe option and fingerprint v5 (002-FR-043, AC-25).</summary>
public sealed class UnsubscribeRequestTests
{
    private static readonly Guid Sender = Guid.Parse("00000000-0000-0000-0000-000000000001");

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Hosted")]
    [InlineData("CUSTOM")]
    [InlineData("none")]
    public void The_mode_is_exactly_hosted_or_custom(string? mode) =>
        Assert.Null(UnsubscribeRequest.TryCreate(mode, mode is null ? null : "https://lists.example.com/u", null));

    [Fact]
    public void Hosted_takes_neither_a_url_nor_a_mailto()
    {
        Assert.Equal((UnsubscribeMode.Hosted, null, null), Parts(UnsubscribeRequest.TryCreate("hosted", null, null)!));
        Assert.Null(UnsubscribeRequest.TryCreate("hosted", "https://lists.example.com/u", null));
        Assert.Null(UnsubscribeRequest.TryCreate("hosted", null, "leave@example.com"));
        Assert.Null(UnsubscribeRequest.TryCreate("hosted", "", null));
    }

    [Fact]
    public void Custom_needs_a_url_or_a_mailto_and_neither_may_be_empty()
    {
        Assert.Null(UnsubscribeRequest.TryCreate("custom", null, null));
        Assert.Null(UnsubscribeRequest.TryCreate("custom", "", "leave@example.com"));
        Assert.Null(UnsubscribeRequest.TryCreate("custom", "https://lists.example.com/u", ""));
        Assert.Equal((UnsubscribeMode.Custom, null, "Leave@example.com"),
            Parts(UnsubscribeRequest.TryCreate("custom", null, "Leave@EXAMPLE.com")!));
    }

    [Theory]
    [InlineData("HTTPS://Lists.Example.COM/U?id=AbC%20d", "https://lists.example.com/U?id=AbC%20d")]
    [InlineData("https://lists.example.com", "https://lists.example.com")]
    [InlineData("https://lists.example.com:443/", "https://lists.example.com:443/")]
    [InlineData("https://lists.example.com:65535?a=b", "https://lists.example.com:65535?a=b")]
    [InlineData("https://xn--mnchen-3ya.example/a..b/%2f", "https://xn--mnchen-3ya.example/a..b/%2f")]
    public void A_url_keeps_everything_after_its_authority_byte_for_byte(string url, string expected) =>
        Assert.Equal(expected, UnsubscribeRequest.TryCreate("custom", url, null)?.Url);

    [Theory]
    [InlineData("http://lists.example.com/u")]
    [InlineData("mailto:leave@example.com")]
    [InlineData("https://")]
    [InlineData("https:///u")]
    [InlineData("https://localhost/u")]
    [InlineData("https://127.0.0.1/u")]
    [InlineData("https://[::1]/u")]
    [InlineData("https://lists.example.com./u")]
    [InlineData("https://user@lists.example.com/u")]
    [InlineData("https://lists.example.com:0/u")]
    [InlineData("https://lists.example.com:065/u")]
    [InlineData("https://lists.example.com:65536/u")]
    [InlineData("https://lists.example.com:/u")]
    [InlineData("https://lists_x.example.com/u")]
    [InlineData("https://lists.example.com/u#top")]
    [InlineData("https://lists.example.com/a b")]
    [InlineData("https://lists.example.com/<u>")]
    [InlineData("https://lists.example.com/\"")]
    [InlineData("https://lists.example.com/a\\b")]
    [InlineData("https://lists.example.com/è")]
    [InlineData("https://lists.example.com/u\r\nBcc: x@example.com")]
    [InlineData(" https://lists.example.com/u")]
    public void A_url_outside_the_rules_is_refused(string url) =>
        Assert.Null(UnsubscribeRequest.TryCreate("custom", url, "leave@example.com"));

    [Fact]
    public void A_url_has_at_most_nine_hundred_characters()
    {
        var url = "https://lists.example.com/" + new string('a', 900 - 26);
        Assert.Equal(900, url.Length);
        Assert.NotNull(UnsubscribeRequest.TryCreate("custom", url, null));
        Assert.Null(UnsubscribeRequest.TryCreate("custom", url + "a", null));
    }

    [Theory]
    [InlineData("mailto:leave@example.com")]
    [InlineData("Leave <leave@example.com>")]
    [InlineData("leave@example.com?subject=x")]
    [InlineData("leave@example.com,other@example.com")]
    [InlineData("leave")]
    public void A_mailto_is_one_bare_address(string mailto) =>
        Assert.Null(UnsubscribeRequest.TryCreate("custom", null, mailto));

    [Fact]
    public void The_header_lists_the_url_first_and_encodes_the_mailbox_name()
    {
        Assert.Equal("<https://lists.example.com/u>, <mailto:le+ave%3F%26%25@example.com>",
            UnsubscribeHeaders.Value("https://lists.example.com/u", "le+ave?&%@example.com"));
        Assert.Equal("<mailto:a.b_c~d+e-f@example.com>", UnsubscribeHeaders.Value(null, "a.b_c~d+e-f@example.com"));
        Assert.Equal("<https://lists.example.com/u>", UnsubscribeHeaders.Value("https://lists.example.com/u", null));
        Assert.Null(UnsubscribeHeaders.Value(null, null));
    }

    [Fact]
    public void A_submission_with_unsubscribe_has_a_pinned_v5_fingerprint_that_ignores_the_hosted_link()
    {
        var hosted = Submission(UnsubscribeRequest.TryCreate("hosted", null, null))!;
        var custom = Submission(UnsubscribeRequest.TryCreate("custom", "https://lists.example.com/u?id=1", "Leave@example.com"))!;

        Assert.Equal(5, hosted.FingerprintVersionNumber);
        Assert.Equal("51f805278780605260a5d4ac1fe599a1dabb6d104c0c0ea058a747db28ac039a", Hex(hosted));
        Assert.Equal("6b44d69ea67fe0b244f5196792114ad559110d943a8b6e527fcd7fcbcceacbe3", Hex(custom));
        // Without the option nothing changes.
        Assert.Equal(1, Submission(null)!.FingerprintVersionNumber);

        var linked = hosted.WithUnsubscribeLink("https://mail.example.com/api/email/unsubscribe/token");
        Assert.Equal(Hex(hosted), Hex(linked));
        Assert.Equal((null, "https://mail.example.com/api/email/unsubscribe/token"), (hosted.UnsubscribeUrl, linked.UnsubscribeUrl));
        Assert.Equal("https://lists.example.com/u?id=1", custom.UnsubscribeUrl);
        Assert.Equal(custom.UnsubscribeUrl, custom.WithUnsubscribeLink("https://mail.example.com/x").UnsubscribeUrl);
    }

    [Fact]
    public void Hosted_needs_exactly_one_recipient_and_no_copies()
    {
        var hosted = UnsubscribeRequest.TryCreate("hosted", null, null);
        Assert.Null(EmailSubmission.TryCreate(Sender, "sender@example.com", ["a@example.org", "b@example.org"], "Hello", "Body",
            null, "k", unsubscribe: hosted));
        Assert.Null(EmailSubmission.TryCreate(Sender, "sender@example.com", ["a@example.org"], "Hello", "Body",
            null, "k", cc: ["b@example.org"], unsubscribe: hosted));
        Assert.Null(EmailSubmission.TryCreate(Sender, "sender@example.com", ["a@example.org"], "Hello", "Body",
            null, "k", bcc: ["b@example.org"], unsubscribe: hosted));
        var custom = UnsubscribeRequest.TryCreate("custom", null, "leave@example.com");
        Assert.NotNull(EmailSubmission.TryCreate(Sender, "sender@example.com", ["a@example.org"], "Hello", "Body",
            null, "k", cc: ["b@example.org"], unsubscribe: custom));
    }

    private static EmailSubmission? Submission(UnsubscribeRequest? unsubscribe) => EmailSubmission.TryCreate(Sender,
        "sender@example.com", ["a@example.org"], "Hello", "Body", null, "k", unsubscribe: unsubscribe);

    private static string Hex(EmailSubmission submission) => Convert.ToHexStringLower(submission.CopyFingerprint());

    private static (UnsubscribeMode, string?, string?) Parts(UnsubscribeRequest request) =>
        (request.Mode, request.Url, request.Mailto);

    [Theory]
    [InlineData("https://mail.example.com", "https://mail.example.com")]
    [InlineData(" HTTPS://Mail.Example.com/ ", "https://mail.example.com")]
    [InlineData("https://mail.example.com:8443", "https://mail.example.com:8443")]
    public void A_public_base_address_is_a_scheme_and_an_authority(string value, string expected) =>
        Assert.Equal(expected, UnsubscribeRequest.NormalizeBaseUrl(value));

    [Theory]
    [InlineData("http://mail.example.com")]
    [InlineData("mail.example.com")]
    [InlineData("https://mail.example.com/app")]
    [InlineData("https://mail.example.com//")]
    [InlineData("https://mail.example.com?a=1")]
    [InlineData("https://user@mail.example.com")]
    [InlineData("https://localhost")]
    [InlineData("https://192.0.2.1")]
    public void Anything_else_is_not_a_public_base_address(string value) =>
        Assert.Null(UnsubscribeRequest.NormalizeBaseUrl(value));
}
