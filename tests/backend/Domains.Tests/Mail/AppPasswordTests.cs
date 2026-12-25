using Rystem.CommunicationServices.Domains.Mail.Authentication;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Mail;

public sealed class AppPasswordTests
{
    [Fact]
    public void A_new_password_is_random_and_only_its_slow_digest_is_kept()
    {
        var created = AppPassword.Create();
        var other = AppPassword.Create();

        Assert.Matches("^rym_[a-z2-7]{34}$", created.Text);
        Assert.NotEqual(created.Text, other.Text);
        Assert.NotEqual(created.Selector, other.Selector);
        Assert.NotEqual(created.Salt, other.Salt);
        Assert.Equal(32, created.Digest.Length);
        Assert.True(created.Iterations >= 100_000);
        Assert.DoesNotContain(created.Text, created.ToString());
    }

    [Fact]
    public void The_typed_password_is_recognised_in_any_case_and_only_its_secret_matches()
    {
        var created = AppPassword.Create();

        var typed = AppPassword.TryParse(created.Text.ToUpperInvariant());

        Assert.NotNull(typed);
        Assert.Equal(created.Selector, typed.Selector);
        Assert.True(typed.Matches(created.Salt, created.Iterations, created.Digest));
        var wrong = created.Text[..^1] + (created.Text[^1] == 'a' ? 'b' : 'a');
        Assert.False(AppPassword.TryParse(wrong)!.Matches(created.Salt, created.Iterations, created.Digest));
        Assert.DoesNotContain(created.Text[12..], typed.ToString());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("correct horse battery staple")]
    [InlineData("rym_abcdefgh")]
    [InlineData("rym_abcdefgh234567abcdefgh234567abcdefgh")]
    [InlineData("rym_abcdefgh234567abcdefgh234567abc1")]
    [InlineData("abc_abcdefgh234567abcdefgh234567abcd")]
    public void Anything_else_is_not_an_app_password(string? value) => Assert.Null(AppPassword.TryParse(value));

    [Fact]
    public void Scopes_have_names_and_unknown_or_empty_ones_are_refused()
    {
        Assert.Equal(MailScopes.Imap | MailScopes.Smtp, MailScopeNames.Parse(["imap", "smtp"]));
        Assert.Equal(MailScopes.Rest, MailScopeNames.Parse(["rest", "rest"]));
        Assert.Null(MailScopeNames.Parse([]));
        Assert.Null(MailScopeNames.Parse(null));
        Assert.Null(MailScopeNames.Parse(["imap", "pop3"]));
        Assert.Equal(["imap", "smtp"], MailScopeNames.Names(MailScopes.Smtp | MailScopes.Imap));
    }
}
