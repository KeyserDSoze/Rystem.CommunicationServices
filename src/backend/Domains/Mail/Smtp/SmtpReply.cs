using System.Text;

namespace Rystem.CommunicationServices.Domains.Mail.Smtp;

/// <summary>One SMTP reply. The texts are fixed words of this server, never anything a peer sent.</summary>
public sealed record SmtpReply(int Code, string? Enhanced, params string[] Lines)
{
    public bool IsSuccess => Code is >= 200 and < 300;

    public byte[] ToBytes()
    {
        var reply = new StringBuilder();
        for (var i = 0; i < Lines.Length; i++)
        {
            if (Lines[i].Any(c => c is < ' ' or > '~'))
                throw new ArgumentException("A reply line is printable ASCII.");
            reply.Append(Code).Append(i == Lines.Length - 1 ? ' ' : '-');
            if (Enhanced is not null) reply.Append(Enhanced).Append(' ');
            reply.Append(Lines[i]).Append("\r\n");
        }
        return Encoding.ASCII.GetBytes(reply.ToString());
    }
}
