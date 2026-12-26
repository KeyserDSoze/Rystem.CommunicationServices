using System.Net;
using Rystem.CommunicationServices.Business.Mail.Inbound;

namespace Rystem.CommunicationServices.MailHost.Smtp;

public enum SmtpSignInResult { Success, Failed, Throttled, Unavailable, TooManyConnections }

/// <param name="Handler">What the signed-in user may do with mail.</param>
/// <param name="Lease">One of the user's connections, given back when the session ends.</param>
/// <param name="Expires">When the token the user signed in with ends.</param>
/// <param name="Room">Room for one of the user's messages, held until it has been handled; null when there is none
/// now.</param>
public sealed record SmtpSignIn(SmtpSignInResult Result, IInboundMailHandler? Handler = null, IDisposable? Lease = null,
    Func<IDisposable?>? Room = null, Func<CancellationToken, Task<bool>>? Current = null, DateTimeOffset? Expires = null);

/// <summary>A listener with sign-in is a submission listener: it takes no mail from anyone who has not signed in
/// over TLS (008-FR-025, 009-US-03).</summary>
public interface ISmtpAuthentication
{
    Task<SmtpSignIn> SignInAsync(string user, string secret, IPAddress client, CancellationToken ct);
    /// <summary>OAUTHBEARER and XOAUTH2.</summary>
    Task<SmtpSignIn> SignInWithTokenAsync(string user, string token, IPAddress client, CancellationToken ct) =>
        Task.FromResult(new SmtpSignIn(SmtpSignInResult.Failed));
}
