using System.Net;
using System.Text;
using Rystem.CommunicationServices.Domains.Mail.Smtp;
using Xunit;

namespace Rystem.CommunicationServices.Domains.Tests.Mail;

public sealed class TraceHeadersTests
{
    private static IReadOnlyList<HeaderField> Fields(string text) => TraceHeaders.Fields(Encoding.Latin1.GetBytes(text));

    [Fact]
    public void The_top_header_is_read_field_by_field()
    {
        const string text = "Received: from a\r\n\tby b\r\nSubject:  Hi \r\nbroken line\r\nTo: x@y.test\r\n\r\nFrom: body@not.header\r\n";
        var fields = Fields(text);
        Assert.Equal(["Received", "Subject", "To"], fields.Select(x => x.Name));
        Assert.Equal("from a\tby b", fields[0].Value);
        Assert.Equal("Received: from a\r\n\tby b\r\n", text.Substring(fields[0].Offset, fields[0].Length));
        Assert.Equal("Hi", fields[1].Value);
        Assert.Equal("To: x@y.test\r\n", text.Substring(fields[2].Offset, fields[2].Length));
    }

    [Fact]
    public void A_message_that_has_gone_around_is_refused()
    {
        string Hops(int count) => string.Concat(Enumerable.Repeat("Received: by x\r\n", count)) + "\r\n";
        Assert.False(TraceHeaders.Loops(Fields(Hops(100)), ["anna@mail.test"]));
        Assert.True(TraceHeaders.Loops(Fields(Hops(101)), ["anna@mail.test"]));
        Assert.True(TraceHeaders.Loops(Fields("Delivered-To: <Anna@Mail.Test>\r\n\r\n"), ["anna@mail.test"]));
        Assert.True(TraceHeaders.Loops(Fields("delivered-to: anna@mail.test\r\n\r\n"), ["anna@mail.test"]));
        Assert.False(TraceHeaders.Loops(Fields("Delivered-To: other@mail.test\r\n\r\n"), ["anna@mail.test"]));
    }

    [Theory]
    [InlineData("Authentication-Results: mx.test; spf=pass", true)]
    [InlineData("authentication-results: (forged) MX.TEST. 1; none", true)]
    [InlineData("Authentication-Results: \"mx.test\"; dkim=pass", true)]
    [InlineData("Authentication-Results:\r\n mx.test; dmarc=pass", true)]
    [InlineData("Authentication-Results: other.test; spf=pass smtp.mailfrom=mx.test", false)]
    [InlineData("X-Authentication-Results: mx.test; spf=pass", false)]
    public void Only_this_server_speaks_in_its_name(string header, bool ours) =>
        Assert.Equal(ours, TraceHeaders.ClaimsAuthority(Assert.Single(Fields(header + "\r\n\r\n")), "mx.test"));

    [Fact]
    public void The_added_fields_carry_nothing_a_client_could_forge_lines_with()
    {
        Assert.Equal("Return-Path: <bob@sender.test>\r\n", TraceHeaders.ReturnPath("bob@sender.test"));
        Assert.Equal("Return-Path: <>\r\n", TraceHeaders.ReturnPath(""));
        var now = new DateTimeOffset(2026, 12, 25, 10, 4, 5, TimeSpan.Zero);
        Assert.Equal("Received: from client.example ([203.0.113.7])\r\n\tby mx.test with ESMTPS id 0f0f;\r\n" +
            "\tFri, 25 Dec 2026 10:04:05 +0000\r\n",
            TraceHeaders.Received("client.example", IPAddress.Parse("203.0.113.7"), "mx.test", true, "0f0f", now));
        var hostile = TraceHeaders.Received("a)\r\nBcc: x", IPAddress.Parse("::ffff:203.0.113.7"), "mx.test", false, "0f0f", now);
        Assert.StartsWith("Received: from unknown ([203.0.113.7])\r\n\tby mx.test with ESMTP id", hostile);
        Assert.Contains("([IPv6:2001:db8::1])",
            TraceHeaders.Received("[IPv6:2001:db8::1]", IPAddress.Parse("2001:db8::1"), "mx.test", false, "1", now));
        Assert.Equal("Authentication-Results: mx.test;\r\n\tspf=pass smtp.mailfrom=sender.test;\r\n" +
            "\tdkim=pass header.d=sender.test;\r\n\tdkim=pass header.d=other.test;\r\n\tdmarc=pass header.from=sender.test\r\n",
            TraceHeaders.AuthenticationResults("mx.test", "pass", "sender.test", "pass", ["sender.test", "other.test"], "pass", "sender.test"));
        Assert.Equal("Authentication-Results: mx.test;\r\n\tspf=none;\r\n\tdkim=none;\r\n\tdmarc=none\r\n",
            TraceHeaders.AuthenticationResults("mx.test", "none", null, "none", [], "none", null));
    }
}
