using System.Net;
using Rystem.CommunicationServices.Business.Mail.Authentication;
using Rystem.CommunicationServices.Business.Mail.Submission;
using Rystem.CommunicationServices.Domains.Mail.Authentication;
using Rystem.CommunicationServices.MailHost.Hosting;
using Rystem.CommunicationServices.MailHost.Smtp;

namespace Rystem.CommunicationServices.MailHost.Submission;

/// <summary>Sign-in with an app password that allows sending, or a token of the organization's identity provider (009-US-01). Attempts are counted and throttled for all
/// nodes by the database.</summary>
public sealed class SubmissionAuthentication(IMailAuthenticator authenticator, SubmissionService submissions,
    PrincipalConnections principals, SemaphoreSlim processing, UploadBudget uploads) : ISmtpAuthentication
{
    public async Task<SmtpSignIn> SignInAsync(string user, string secret, IPAddress client, CancellationToken ct) =>
        Session(await authenticator.AuthenticateAsync(user, secret, MailScopes.Smtp, client, ct));

    public async Task<SmtpSignIn> SignInWithTokenAsync(string user, string token, IPAddress client, CancellationToken ct) =>
        Session(await authenticator.AuthenticateTokenAsync(user, token, MailScopes.Smtp, client, ct));

    private SmtpSignIn Session(MailAuthResult result)
    {
        if (result.Status != MailAuthStatus.Success)
            return new(result.Status switch
            {
                MailAuthStatus.Failed => SmtpSignInResult.Failed,
                MailAuthStatus.Throttled => SmtpSignInResult.Throttled,
                _ => SmtpSignInResult.Unavailable
            });
        var identity = result.Identity!;
        return principals.Enter(identity.PrincipalId) is { } lease
            ? new(SmtpSignInResult.Success,
                new SubmissionMailHandler(identity, authenticator, submissions, processing, Count), lease,
                // DATA does not say how large it is: the largest size accepted.
                () => uploads.Reserve(identity.PrincipalId, SubmissionService.MaximumMessageBytes),
                token => authenticator.IsCurrentAsync(identity, MailScopes.Smtp, token), identity.Expires)
            : new(SmtpSignInResult.TooManyConnections);
    }

    private static void Count(SubmissionStatus status) => SmtpMetrics.SendingRefusals.Add(1,
        new KeyValuePair<string, object?>("reason", status switch
        {
            SubmissionStatus.SendingPaused => "paused",
            SubmissionStatus.SendingLimit => "limit",
            _ => "too_many_recipients"
        }));
}
