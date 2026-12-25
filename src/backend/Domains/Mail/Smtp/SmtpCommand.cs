namespace Rystem.CommunicationServices.Domains.Mail.Smtp;

public enum SmtpVerb { Helo, Ehlo, Mail, Rcpt, Data, Rset, Noop, Quit, Vrfy, Help, StartTls, Expn, Auth, Bdat }

/// <param name="Size">The SIZE a sender declared with MAIL.</param>
public sealed record SmtpCommand(SmtpVerb Verb, string Argument = "", MailPath? Path = null, long? Size = null);
