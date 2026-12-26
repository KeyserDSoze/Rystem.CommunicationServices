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

    public static AccessNotice InvitationCreated(DateTimeOffset at, DateTimeOffset expires) => new(
        "One-time code for your mail settings / Codice monouso per le impostazioni di posta",
        $"An administrator of your organization created a one-time code for the mail settings page on {Time(at)}. " +
        $"Whoever has the code can create app passwords for your account until {Time(expires)}. " +
        "If you did not expect it, tell your administrator: a new code or disabling the account cancels it. " +
        "App passwords already made with it stay until they are revoked.\n" +
        "The code itself is not in this message.\n\n----\n\n" +
        $"Un amministratore della tua organizzazione ha creato il {Time(at)} un codice monouso per la pagina delle impostazioni di posta. " +
        $"Chi possiede il codice può creare password per le app sul tuo account fino al {Time(expires)}. " +
        "Se non te lo aspettavi, avvisa l'amministratore: un nuovo codice o la disattivazione dell'account lo annullano. " +
        "Le password per le app già create con il codice restano finché non vengono revocate.\n" +
        "Il codice non è contenuto in questo messaggio.\n");

    /// <param name="invited">Signed in with a one-time code rather than with the identity provider.</param>
    public static AccessNotice SelfIssued(string name, MailScopes scopes, DateTimeOffset at, DateTimeOffset? expires, bool invited)
    {
        var english = $"A new app password was created on the mail settings page after signing in with {(invited ? "an invitation code" : "your organization's identity provider")}.\n\n" +
            $"Name: \"{name}\"\nAllows: {Allows(scopes, "reading your mail (IMAP)", "sending mail as you (SMTP)", " and ")}\n" +
            $"Created: {Time(at)}\nExpires: {(expires is { } end ? Day(end) : "never")}\n\n" +
            "If it was not you, revoke it on that page or ask your administrator to revoke it.\nThe password itself is not in this message.\n";
        var italian = $"Una nuova password per le app è stata creata dalla pagina delle impostazioni di posta dopo l'accesso con {(invited ? "un codice di invito" : "il provider di identità della tua organizzazione")}.\n\n" +
            $"Nome: \"{name}\"\nConsente: {Allows(scopes, "leggere la tua posta (IMAP)", "inviare posta a tuo nome (SMTP)", " e ")}\n" +
            $"Creata: {Time(at)}\nScadenza: {(expires is { } until ? Day(until) : "nessuna")}\n\n" +
            "Se non sei stato tu, revocala da quella pagina o chiedi all'amministratore di revocarla.\nLa password non è contenuta in questo messaggio.\n";
        return new("New app password for your account / Nuova password per le app sul tuo account", $"{english}\n----\n\n{italian}");
    }

    public static AccessNotice IdentityLinked(string issuer, DateTimeOffset at, bool byAdministrator) => new(
        "Sign-in linked to your account / Accesso collegato al tuo account",
        $"A sign-in of the identity provider {issuer} was linked to your account on {Time(at)}" +
        (byAdministrator ? " by an administrator of your organization." : " when you signed in to the mail settings page.") +
        " Whoever signs in with it can read and send your mail. If you did not expect it, tell your administrator.\n\n----\n\n" +
        $"Un accesso del provider di identità {issuer} è stato collegato al tuo account il {Time(at)}" +
        (byAdministrator ? " da un amministratore della tua organizzazione." : " quando hai effettuato l'accesso alla pagina delle impostazioni di posta.") +
        " Chi accede con quell'identità può leggere e inviare la tua posta. Se non te lo aspettavi, avvisa l'amministratore.\n");

    private static string Allows(MailScopes scopes, string imap, string smtp, string and) => string.Join(and,
        new[] { scopes.HasFlag(MailScopes.Imap) ? imap : null, scopes.HasFlag(MailScopes.Smtp) ? smtp : null }.OfType<string>());

    private static string Day(DateTimeOffset value) => value.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static string Time(DateTimeOffset value) =>
        value.UtcDateTime.ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture);
}
