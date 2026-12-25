using System.Globalization;
using System.Text;
using Rystem.CommunicationServices.Domains.Mail.Authentication;

namespace Rystem.CommunicationServices.Domains.Mail.Mailboxes;

/// <summary>What a mail user is told about an app password of theirs (OQ-031). Never any part of the password.
/// Written in English and Italian because the reader's language is not known.</summary>
public sealed record AccessNotice(string Subject, string Text)
{
    public static AccessNotice Issued(string name, MailScopes scopes, DateTimeOffset at, DateTimeOffset? expires)
    {
        var english = new StringBuilder()
            .Append("An administrator of your organization created an app password for your account.\n\n")
            .Append($"Name: \"{name}\"\n")
            .Append($"Allows: {Allows(scopes, "reading your mail (IMAP)", "sending mail as you (SMTP)", " and ")}\n")
            .Append($"Created: {Time(at)}\n")
            .Append($"Expires: {(expires is { } end ? Day(end) : "never")}\n\n")
            .Append("Whoever holds this password can use your account from a mail program. ")
            .Append("If you did not expect it, ask your administrator to revoke it.\n")
            .Append("The password itself is not in this message.\n");
        var italian = new StringBuilder()
            .Append("Un amministratore della tua organizzazione ha creato una password per le app sul tuo account.\n\n")
            .Append($"Nome: \"{name}\"\n")
            .Append($"Consente: {Allows(scopes, "leggere la tua posta (IMAP)", "inviare posta a tuo nome (SMTP)", " e ")}\n")
            .Append($"Creata: {Time(at)}\n")
            .Append($"Scadenza: {(expires is { } until ? Day(until) : "nessuna")}\n\n")
            .Append("Chi possiede questa password può usare il tuo account da un programma di posta. ")
            .Append("Se non te lo aspettavi, chiedi all'amministratore di revocarla.\n")
            .Append("La password non è contenuta in questo messaggio.\n");
        return new("New app password for your account / Nuova password per le app sul tuo account",
            $"{english}\n----\n\n{italian}");
    }

    public static AccessNotice Revoked(string name, DateTimeOffset at) => new(
        "App password revoked / Password per le app revocata",
        $"An administrator of your organization revoked the app password \"{name}\" of your account on {Time(at)}. " +
        "Mail programs that use it can no longer sign in.\n\n----\n\n" +
        $"Un amministratore della tua organizzazione ha revocato la password per le app \"{name}\" del tuo account il {Time(at)}. " +
        "I programmi di posta che la usano non possono più accedere.\n");

    private static string Allows(MailScopes scopes, string imap, string smtp, string and) => string.Join(and,
        new[] { scopes.HasFlag(MailScopes.Imap) ? imap : null, scopes.HasFlag(MailScopes.Smtp) ? smtp : null }.OfType<string>());

    private static string Day(DateTimeOffset value) => value.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static string Time(DateTimeOffset value) =>
        value.UtcDateTime.ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture);
}
