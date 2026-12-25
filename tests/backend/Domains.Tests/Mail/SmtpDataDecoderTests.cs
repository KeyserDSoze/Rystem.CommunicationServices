using System.Buffers;
using System.Text;
using Rystem.CommunicationServices.Domains.Mail.Smtp;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Mail;

public sealed class SmtpDataDecoderTests
{
    private sealed record Decoded(SmtpDataStatus Status, string Output, int Consumed, SmtpDataProblem Problem);

    private static Decoded Decode(string input, long maximum = 1_000_000, params int[] splits)
    {
        var bytes = Encoding.Latin1.GetBytes(input);
        var decoder = new SmtpDataDecoder(maximum);
        var output = new ArrayBufferWriter<byte>();
        var status = SmtpDataStatus.NeedMore;
        var total = 0;
        var start = 0;
        foreach (var end in splits.Append(bytes.Length))
        {
            if (status != SmtpDataStatus.NeedMore) break;
            status = decoder.Decode(bytes.AsSpan(start, end - start), output, out var consumed);
            total += consumed;
            start = end;
        }
        return new(status, Encoding.Latin1.GetString(output.WrittenSpan), total, decoder.Problem);
    }

    [Theory]
    [InlineData(".\r\n", "")]
    [InlineData("a\r\n.\r\n", "a\r\n")]
    [InlineData("a\r\n\r\nb\r\n.\r\n", "a\r\n\r\nb\r\n")]
    // Dot unstuffing (RFC 5321 4.5.2).
    [InlineData("..\r\n.\r\n", ".\r\n")]
    [InlineData("..a\r\n...b\r\n.\r\n", ".a\r\n..b\r\n")]
    [InlineData(".a\r\n.\r\n", "a\r\n")]
    [InlineData("a.\r\n. \r\n.\r\n", "a.\r\n \r\n")]
    public void The_data_ends_only_at_a_dot_on_a_line_of_its_own(string input, string output)
    {
        var result = Decode(input);
        Assert.Equal((SmtpDataStatus.Complete, output, SmtpDataProblem.None, input.Length),
            (result.Status, result.Output, result.Problem, result.Consumed));
    }

    [Fact]
    public void Bytes_after_the_end_are_not_data()
    {
        var result = Decode("a\r\n.\r\nMAIL FROM:<>\r\n");
        Assert.Equal((SmtpDataStatus.Complete, "a\r\n", 6), (result.Status, result.Output, result.Consumed));
    }

    [Theory]
    [InlineData("a\r\n")]
    [InlineData("a\r\n.")]
    [InlineData("a\r\n.\r")]
    [InlineData("a.\r\n")]
    public void Without_the_terminator_more_is_needed(string input) =>
        Assert.Equal(SmtpDataStatus.NeedMore, Decode(input).Status);

    [Fact]
    public void Every_way_of_splitting_the_stream_gives_the_same_message()
    {
        const string input = "Subject: x\r\n\r\n..dot\r\n.a\r\nend\r\n.\r\nQUIT\r\n";
        var whole = Decode(input);
        Assert.Equal(SmtpDataStatus.Complete, whole.Status);
        for (var first = 0; first <= input.Length; first++)
            for (var second = first; second <= input.Length; second++)
                Assert.Equal(whole, Decode(input, splits: [first, second]));
        Assert.Equal(whole, Decode(input, splits: Enumerable.Range(1, input.Length - 1).ToArray()));
    }

    [Theory]
    // SMTP smuggling: every non-standard terminator ends the connection, not the message.
    [InlineData("a\n.\r\nMAIL FROM:<>\r\n", SmtpDataProblem.BareLineBreak)]
    [InlineData("a\r\n.\nMAIL FROM:<>\r\n", SmtpDataProblem.BareLineBreak)]
    [InlineData("a\n.\nMAIL FROM:<>\r\n", SmtpDataProblem.BareLineBreak)]
    [InlineData("a\r.\r\nMAIL FROM:<>\r\n", SmtpDataProblem.BareLineBreak)]
    [InlineData("a\r\n.\rMAIL FROM:<>\r\n", SmtpDataProblem.BareLineBreak)]
    [InlineData("a\r\r\n.\r\n", SmtpDataProblem.BareLineBreak)]
    [InlineData("a\r\n\n.\r\n", SmtpDataProblem.BareLineBreak)]
    [InlineData(".\n", SmtpDataProblem.BareLineBreak)]
    [InlineData("..\n.\r\n", SmtpDataProblem.BareLineBreak)]
    [InlineData("a\0b\r\n.\r\n", SmtpDataProblem.Nul)]
    [InlineData(".\0\r\n", SmtpDataProblem.Nul)]
    public void A_bare_line_break_or_nul_is_never_repaired(string input, SmtpDataProblem problem)
    {
        for (var split = 0; split <= input.Length; split++)
        {
            var result = Decode(input, splits: [split]);
            Assert.Equal((SmtpDataStatus.Violation, problem), (result.Status, result.Problem));
            Assert.DoesNotContain("MAIL", result.Output);
        }
    }

    [Fact]
    public void A_text_line_holds_998_octets()
    {
        var fits = new string('a', 998) + "\r\n.\r\n";
        Assert.Equal(SmtpDataProblem.None, Decode(fits).Problem);
        // A stuffed dot is not part of the line.
        Assert.Equal(SmtpDataProblem.None, Decode("." + new string('.', 998) + "\r\n.\r\n").Problem);
        var result = Decode(new string('a', 999) + "\r\nmore\r\n.\r\n");
        // The message is read to its end so the reply is heard, and nothing more of it is kept.
        Assert.Equal((SmtpDataStatus.Complete, SmtpDataProblem.LineTooLong), (result.Status, result.Problem));
        Assert.True(result.Output.Length <= 998);
    }

    [Fact]
    public void The_size_limit_counts_the_message_and_keeps_nothing_beyond_it()
    {
        Assert.Equal(SmtpDataProblem.None, Decode("abcd\r\n.\r\n", maximum: 6).Problem);
        var result = Decode("abcde\r\n" + string.Concat(Enumerable.Repeat("x\r\n", 100)) + ".\r\n", maximum: 6);
        Assert.Equal((SmtpDataStatus.Complete, SmtpDataProblem.TooLarge), (result.Status, result.Problem));
        Assert.True(result.Output.Length <= 6);
    }

    [Fact]
    public void The_header_block_is_bounded_in_fields_and_bytes()
    {
        var fields = string.Concat(Enumerable.Range(0, 500).Select(i => $"X-{i}: a\r\n folded\r\n"));
        Assert.Equal(SmtpDataProblem.None, Decode(fields + "\r\nX-501: in the body\r\n.\r\n").Problem);
        Assert.Equal(SmtpDataProblem.TooManyHeaders, Decode(fields + "X-500: a\r\n\r\n.\r\n").Problem);

        var line = "X: " + new string('a', 995) + "\r\n";
        var large = string.Concat(Enumerable.Repeat(line, 263));
        Assert.Equal(SmtpDataProblem.HeaderTooLarge, Decode(large + "\r\n.\r\n").Problem);
        // The same bytes in the body are fine.
        Assert.Equal(SmtpDataProblem.None, Decode("X: a\r\n\r\n" + large + ".\r\n").Problem);
    }

    [Fact]
    public void A_line_break_violation_is_terminal_even_after_another_problem()
    {
        var result = Decode(new string('a', 999) + "\r\nb\n.\r\n");
        Assert.Equal((SmtpDataStatus.Violation, SmtpDataProblem.BareLineBreak), (result.Status, result.Problem));
    }
}
