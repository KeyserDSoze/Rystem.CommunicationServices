using System.Text;

namespace Rystem.CommunicationServices.Tests.Mail;

/// <summary>Delivery reports shaped like the ones large mail servers send.</summary>
internal static class SyntheticDsn
{
    public static string Group(string recipient, string action = "failed", string status = "5.1.1") => $"""
        Final-Recipient: rfc822; {recipient}
        Original-Recipient: rfc822;{recipient}
        Action: {action}
        Status: {status}
        Remote-MTA: dns; mx.example.org
        Diagnostic-Code: smtp; 550 {status} <{recipient}>: Recipient address
            rejected: User unknown in virtual mailbox table
        """;

    /// <summary>As Postfix writes it, with the whole returned message.</summary>
    public static byte[] Postfix(string to, params string[] groups) => Bytes($"""
        Return-Path: <>
        From: MAILER-DAEMON@mx.example.org (Mail Delivery System)
        To: {to}
        Subject: Undelivered Mail Returned to Sender
        MIME-Version: 1.0
        Content-Type: multipart/report; report-type=delivery-status;
            boundary="4X12ABCD.1798192800/mx.example.org"
        Auto-Submitted: auto-replied

        This is a MIME-encapsulated message.

        --4X12ABCD.1798192800/mx.example.org
        Content-Description: Notification
        Content-Type: text/plain; charset=us-ascii

        This is the mail system at host mx.example.org.

        --4X12ABCD.1798192800/mx.example.org
        Content-Description: Delivery report
        Content-Type: message/delivery-status

        Reporting-MTA: dns; mx.example.org
        X-Postfix-Queue-ID: 4X12ABCD
        X-Postfix-Sender: rfc822; {to}
        Arrival-Date: Fri, 25 Dec 2026 10:00:00 +0000 (UTC)

        {string.Join("\n\n", groups)}

        --4X12ABCD.1798192800/mx.example.org
        Content-Description: Undelivered Message
        Content-Type: message/rfc822
        Content-Transfer-Encoding: 8bit

        From: sender@mail.test
        Subject: Città

        Perché no.

        --4X12ABCD.1798192800/mx.example.org--

        """);

    /// <summary>As Gmail writes it: the human part is a tree of its own, and only headers are returned.</summary>
    public static byte[] Gmail(string to, string group) => Bytes($"""
        From: Mail Delivery Subsystem <mailer-daemon@googlemail.test>
        To: {to}
        Subject: Delivery Status Notification (Failure)
        MIME-Version: 1.0
        Content-Type: multipart/report; boundary="000000000000a1"; report-type=delivery-status

        --000000000000a1
        Content-Type: multipart/related; boundary="000000000000b2"

        --000000000000b2
        Content-Type: text/html; charset="UTF-8"
        Content-Transfer-Encoding: quoted-printable

        <p>Address not found</p>

        --000000000000b2--
        --000000000000a1
        Content-Type: message/delivery-status

        Reporting-MTA: dns; googlemail.test
        Received-From-MTA: dns; bounce.mail.test
        Arrival-Date: Fri, 25 Dec 2026 02:00:00 -0800 (PST)

        {group}

        --000000000000a1
        Content-Type: text/rfc822-headers

        Subject: x

        --000000000000a1--

        """);

    /// <summary>A complaint report (ARF), which this listener never acts on.</summary>
    public static byte[] Complaint(string to) => Bytes($"""
        From: feedback@isp.test
        To: {to}
        MIME-Version: 1.0
        Content-Type: multipart/report; report-type=feedback-report; boundary="c"

        --c
        Content-Type: text/plain

        abuse

        --c
        Content-Type: message/feedback-report

        Feedback-Type: abuse
        User-Agent: x/1
        Version: 1

        --c--

        """);

    public static byte[] AutoReply(string to) => Bytes($"""
        From: first@example.org
        To: {to}
        Subject: Out of office
        Content-Type: text/plain

        Final-Recipient: rfc822; first@example.org
        Action: failed
        Status: 5.1.1

        """);

    public static byte[] Bytes(string text) => Encoding.UTF8.GetBytes(text.ReplaceLineEndings("\r\n"));
}
