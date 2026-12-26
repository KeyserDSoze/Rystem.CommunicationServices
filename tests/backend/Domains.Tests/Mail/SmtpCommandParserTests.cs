using System.Text;
using Rystem.CommunicationServices.Domains.Mail.Smtp;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Mail;

public sealed class SmtpCommandParserTests
{
    private static SmtpParse Parse(string line) => SmtpCommandParser.Parse(Encoding.Latin1.GetBytes(line));

    private static SmtpCommand Command(string line)
    {
        var parsed = Parse(line);
        Assert.Null(parsed.Error);
        return parsed.Command!;
    }

    private static (int, string?) Error(string line)
    {
        var parsed = Parse(line);
        Assert.Null(parsed.Command);
        Assert.NotNull(parsed.Error);
        return (parsed.Error.Code, parsed.Error.Enhanced);
    }

    [Theory]
    [InlineData("HELO client.example", SmtpVerb.Helo, "client.example")]
    [InlineData("ehlo client.example", SmtpVerb.Ehlo, "client.example")]
    [InlineData("EhLo [192.0.2.1]", SmtpVerb.Ehlo, "[192.0.2.1]")]
    [InlineData("EHLO [IPv6:2001:db8::1]", SmtpVerb.Ehlo, "[IPv6:2001:db8::1]")]
    [InlineData("DATA", SmtpVerb.Data, "")]
    [InlineData("data ", SmtpVerb.Data, "")]
    [InlineData("RSET", SmtpVerb.Rset, "")]
    [InlineData("NOOP", SmtpVerb.Noop, "")]
    [InlineData("NOOP anything at all", SmtpVerb.Noop, "")]
    [InlineData("QUIT", SmtpVerb.Quit, "")]
    [InlineData("VRFY someone", SmtpVerb.Vrfy, "")]
    [InlineData("HELP", SmtpVerb.Help, "")]
    [InlineData("HELP MAIL", SmtpVerb.Help, "")]
    [InlineData("STARTTLS", SmtpVerb.StartTls, "")]
    [InlineData("EXPN list", SmtpVerb.Expn, "")]
    [InlineData("AUTH PLAIN AGZvbwBiYXI=", SmtpVerb.Auth, "")]
    [InlineData("BDAT 5 LAST", SmtpVerb.Bdat, "")]
    public void The_commands_of_the_protocol_are_read(string line, SmtpVerb verb, string argument)
    {
        var command = Command(line);
        Assert.Equal((verb, argument), (command.Verb, command.Argument));
    }

    [Theory]
    [InlineData("MAIL FROM:<>", "", null)]
    [InlineData("mail from:<Sender@Example.TEST>", "Sender@Example.TEST", null)]
    [InlineData("MAIL FROM:<a.b+c@mail.example> SIZE=1234", "a.b+c@mail.example", 1234L)]
    [InlineData("MAIL FROM:<a@mail.example> BODY=8BITMIME SIZE=0", "a@mail.example", 0L)]
    [InlineData("MAIL FROM:<a@mail.example> body=7bit", "a@mail.example", null)]
    [InlineData("MAIL FROM:<\"a b>\"@mail.example>", "\"a b>\"@mail.example", null)]
    [InlineData("MAIL FROM:<user%other.example@mail.example>", "user%other.example@mail.example", null)]
    public void The_sender_and_its_parameters_are_read(string line, string address, long? size)
    {
        var command = Command(line);
        Assert.Equal(SmtpVerb.Mail, command.Verb);
        Assert.Equal((address, size), (command.Path!.Address, command.Size));
        Assert.Equal(address.Length == 0, command.Path.IsNull);
    }

    [Theory]
    [InlineData("RCPT TO:<b+0123456789abcdef0123456789abcdef@bounce.mail.example>",
        "b+0123456789abcdef0123456789abcdef@bounce.mail.example")]
    [InlineData("rcpt to:<Postmaster>", "Postmaster")]
    [InlineData("RCPT TO:<first!second@mail.example>", "first!second@mail.example")]
    public void The_recipient_is_read_as_sent(string line, string address)
    {
        var command = Command(line);
        Assert.Equal((SmtpVerb.Rcpt, address), (command.Verb, command.Path!.Address));
    }

    [Theory]
    // No space around the colon, angle brackets required (RFC 5321 4.1.2).
    [InlineData("MAIL FROM: <a@mail.example>", 501, "5.5.4")]
    [InlineData("MAIL FROM :<a@mail.example>", 501, "5.5.4")]
    [InlineData("MAIL FROM:a@mail.example", 501, "5.5.4")]
    [InlineData("MAIL TO:<a@mail.example>", 501, "5.5.4")]
    [InlineData("MAIL", 501, "5.5.4")]
    [InlineData("MAIL FROM:<a@mail.example>SIZE=1", 501, "5.5.4")]
    [InlineData("MAIL FROM:<a@mail.example> SIZE=", 501, "5.5.4")]
    [InlineData("MAIL FROM:<a@mail.example> SIZE=abc", 501, "5.5.4")]
    [InlineData("MAIL FROM:<a@mail.example> SIZE=123456789012345678901", 501, "5.5.4")]
    [InlineData("MAIL FROM:<a@mail.example> SIZE=1 SIZE=2", 501, "5.5.4")]
    [InlineData("MAIL FROM:<a@mail.example> BODY=BINARYMIME", 501, "5.5.4")]
    [InlineData("MAIL FROM:<a@mail.example> SMTPUTF8", 555, "5.5.4")]
    [InlineData("MAIL FROM:<a@mail.example> AUTH=<>", 555, "5.5.4")]
    [InlineData("RCPT TO:<>", 501, "5.1.3")]
    [InlineData("RCPT TO:<a@mail.example> NOTIFY=NEVER", 555, "5.5.4")]
    // Source routes and address literals are refused (004-FR-011).
    [InlineData("RCPT TO:<@relay.example:a@mail.example>", 553, "5.1.3")]
    [InlineData("RCPT TO:<a@[192.0.2.1]>", 553, "5.1.3")]
    [InlineData("MAIL FROM:<a@[IPv6:2001:db8::1]>", 553, "5.1.3")]
    [InlineData("RCPT TO:<a@b@mail.example>", 553, "5.1.3")]
    [InlineData("RCPT TO:<a..b@mail.example>", 553, "5.1.3")]
    [InlineData("RCPT TO:<.a@mail.example>", 553, "5.1.3")]
    [InlineData("RCPT TO:<a@-mail.example>", 553, "5.1.3")]
    [InlineData("RCPT TO:<a@mail..example>", 553, "5.1.3")]
    [InlineData("RCPT TO:<a@mail.example.>", 553, "5.1.3")]
    [InlineData("RCPT TO:<a b@mail.example>", 553, "5.1.3")]
    [InlineData("RCPT TO:<a>", 553, "5.1.3")]
    [InlineData("RCPT TO:<a@mail.example", 501, "5.5.4")]
    // Envelope addresses are ASCII; SMTPUTF8 is not offered (004-FR-004).
    [InlineData("RCPT TO:<p\u00c3\u00a9@mail.example>", 553, "5.6.7")]
    [InlineData("MAIL FROM:<a@m\u00c3\u00a4il.example>", 553, "5.6.7")]
    [InlineData("EHLO", 501, "5.5.4")]
    [InlineData("EHLO two words", 501, "5.5.4")]
    [InlineData("HELO bad_name!", 501, "5.5.4")]
    [InlineData("DATA now", 501, "5.5.4")]
    [InlineData("QUIT now", 501, "5.5.4")]
    [InlineData("STARTTLS x", 501, "5.5.4")]
    [InlineData("RSET all", 501, "5.5.4")]
    [InlineData("FOO", 500, "5.5.1")]
    [InlineData("", 500, "5.5.1")]
    [InlineData(" NOOP", 500, "5.5.1")]
    [InlineData("XEXCH50 2 3", 500, "5.5.1")]
    [InlineData("NO\tOP", 500, "5.5.2")]
    [InlineData("NOOP \u0001", 500, "5.5.2")]
    [InlineData("NOOP \u00ff", 500, "5.5.2")]
    public void Anything_outside_the_grammar_is_refused(string line, int code, string enhanced) =>
        Assert.Equal((code, enhanced), Error(line));

    [Fact]
    public void A_local_part_is_at_most_64_octets_and_a_name_has_labels_of_at_most_63()
    {
        Assert.NotNull(Parse($"RCPT TO:<{new string('a', 64)}@mail.example>").Command);
        Assert.Equal((553, "5.1.3"), Error($"RCPT TO:<{new string('a', 65)}@mail.example>"));
        Assert.NotNull(Parse($"RCPT TO:<a@{new string('b', 63)}.example>").Command);
        Assert.Equal((553, "5.1.3"), Error($"RCPT TO:<a@{new string('b', 64)}.example>"));
    }

    [Fact]
    public void A_line_longer_than_the_limit_is_refused()
    {
        Assert.NotNull(Parse("NOOP " + new string('a', 1017)).Command);
        Assert.Equal((500, "5.5.6"), Error("NOOP " + new string('a', 1018)));
    }

    [Theory]
    [InlineData("NOOP\r\nQUIT\r\n", SmtpLineStatus.Complete, 4)]
    [InlineData("\r\n", SmtpLineStatus.Complete, 0)]
    [InlineData("NOOP", SmtpLineStatus.Incomplete, 0)]
    [InlineData("NOOP\r", SmtpLineStatus.Incomplete, 0)]
    [InlineData("NOOP\nQUIT\r\n", SmtpLineStatus.BareLineBreak, 0)]
    [InlineData("NOOP\rQUIT\r\n", SmtpLineStatus.BareLineBreak, 0)]
    [InlineData("NO\0OP\r\n", SmtpLineStatus.Nul, 0)]
    public void Only_cr_lf_ends_a_command_line(string input, SmtpLineStatus status, int length)
    {
        Assert.Equal(status, SmtpCommandParser.FindLine(Encoding.ASCII.GetBytes(input), out var found));
        Assert.Equal(length, found);
    }

    [Fact]
    public void A_line_without_an_end_is_given_up_at_the_limit()
    {
        Assert.Equal(SmtpLineStatus.Incomplete,
            SmtpCommandParser.FindLine(new byte[1023].Select(_ => (byte)'a').ToArray(), out _));
        Assert.Equal(SmtpLineStatus.TooLong,
            SmtpCommandParser.FindLine(new byte[1024].Select(_ => (byte)'a').ToArray(), out _));
        var long_ = Encoding.ASCII.GetBytes(new string('a', 1023) + "\r\n");
        Assert.Equal(SmtpLineStatus.TooLong, SmtpCommandParser.FindLine(long_, out _));
    }

    [Fact]
    public void Only_a_sign_in_of_a_submission_listener_may_be_long()
    {
        var token = new string('a', 7000);
        var line = Encoding.ASCII.GetBytes("auth XOAUTH2 " + token + "\r\n");
        Assert.Equal(SmtpLineStatus.TooLong, SmtpCommandParser.FindLine(line, out _));
        Assert.Equal(SmtpLineStatus.Complete,
            SmtpCommandParser.FindLine(line, out var length, SmtpCommandParser.MaximumSignInLineOctets));
        Assert.Equal("XOAUTH2 " + token, SmtpCommandParser.Parse(line.AsSpan(0, length), submission: true).Command!.Argument);
        Assert.Equal(500, SmtpCommandParser.Parse(line.AsSpan(0, length)).Error!.Code);
        Assert.Equal(500, SmtpCommandParser.Parse(Encoding.ASCII.GetBytes("NOOP " + token), submission: true).Error!.Code);
        Assert.Equal(500, SmtpCommandParser.Parse(
            Encoding.ASCII.GetBytes("AUTH PLAIN " + new string('a', 8192)), submission: true).Error!.Code);
        Assert.True(SmtpCommandParser.IsSignIn("Auth "u8));
        Assert.False(SmtpCommandParser.IsSignIn("AUTH"u8));
        Assert.False(SmtpCommandParser.IsSignIn("NOOP AUTH "u8));
    }

    [Fact]
    public void A_reply_is_one_or_more_lines_of_the_same_code()
    {
        Assert.Equal("250 2.1.0 Ok\r\n", Encoding.ASCII.GetString(new SmtpReply(250, "2.1.0", "Ok").ToBytes()));
        Assert.Equal("250-mail.example\r\n250-SIZE 10\r\n250 PIPELINING\r\n",
            Encoding.ASCII.GetString(new SmtpReply(250, null, "mail.example", "SIZE 10", "PIPELINING").ToBytes()));
        Assert.Equal("214-2.0.0 one\r\n214 2.0.0 two\r\n",
            Encoding.ASCII.GetString(new SmtpReply(214, "2.0.0", "one", "two").ToBytes()));
        // Nothing can inject a second reply.
        Assert.Throws<ArgumentException>(() => new SmtpReply(250, null, "ok\r\n250 more").ToBytes());
    }

    [Fact]
    public void Submission_keeps_what_AUTH_carries_and_accepts_the_AUTH_parameter_of_MAIL()
    {
        var auth = SmtpCommandParser.Parse("AUTH PLAIN AGZvbwBiYXI="u8, submission: true);
        Assert.Equal((SmtpVerb.Auth, "PLAIN AGZvbwBiYXI="), (auth.Command!.Verb, auth.Command.Argument));

        var mail = SmtpCommandParser.Parse("MAIL FROM:<a@example.org> AUTH=<> SIZE=10"u8, submission: true);
        Assert.Equal((SmtpVerb.Mail, 10L), (mail.Command!.Verb, mail.Command.Size!.Value));

        foreach (var line in new[] { "MAIL FROM:<a@example.org> AUTH=", "MAIL FROM:<a@example.org> AUTH=a AUTH=b" })
            Assert.Equal(501, SmtpCommandParser.Parse(System.Text.Encoding.ASCII.GetBytes(line), submission: true).Error!.Code);
        Assert.Equal(555, SmtpCommandParser.Parse("RCPT TO:<a@example.org> AUTH=<>"u8, submission: true).Error!.Code);
        Assert.Equal(555, SmtpCommandParser.Parse("MAIL FROM:<a@example.org> AUTH=<>"u8).Error!.Code);
    }
}
