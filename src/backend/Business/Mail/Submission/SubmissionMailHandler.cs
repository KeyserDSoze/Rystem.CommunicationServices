using Rystem.CommunicationServices.Business.Mail.Authentication;
using Rystem.CommunicationServices.Business.Mail.Inbound;
using Rystem.CommunicationServices.Domains.Email;
using Rystem.CommunicationServices.Domains.Mail.Authentication;
using Rystem.CommunicationServices.Domains.Mail.Smtp;

namespace Rystem.CommunicationServices.Business.Mail.Submission;

/// <summary>What one signed-in user may do with mail over SMTP (009-US-03): the answers for the decisions of
/// <see cref="SubmissionService"/>. The credential is looked at again before a message is begun and before it is
/// taken.</summary>
/// <param name="processing">How many messages this process examines and stores at once.</param>
/// <param name="refused">Told of each refusal by the organization's sending limits or pause, for counting.</param>
public sealed class SubmissionMailHandler(MailIdentity identity, IMailAuthenticator authenticator,
    SubmissionService submissions, SemaphoreSlim processing, Action<SubmissionStatus>? refused = null) : IInboundMailHandler
{
    private static readonly TimeSpan ProcessingPatience = TimeSpan.FromSeconds(30);
    // The connection closes: what allowed the session is gone.
    private static SmtpReply Ended => new(421, "4.7.0", "This session may not send any more");
    private static SmtpReply Busy => new(451, "4.3.2", "Busy, try again later");

    public async Task<InboundStart> BeginAsync(InboundEnvelope envelope, CancellationToken ct)
    {
        if (!await authenticator.IsCurrentAsync(identity, MailScopes.Smtp, ct)) return new(Ended, null);
        if (SenderAddress.Normalize(envelope.Sender) is not { } sender) return new(Reply(SubmissionStatus.NotAuthorized), null);
        var status = await submissions.CheckAsync(identity, sender, [], ct);
        return status == SubmissionStatus.Accepted
            ? new(new(250, "2.1.0", "Ok"), new Transaction(this, sender))
            : new(Refused(status), null);
    }

    private sealed class Transaction(SubmissionMailHandler owner, string sender) : IInboundTransaction
    {
        private readonly List<string> recipients = [];

        public async Task<SmtpReply> AddRecipientAsync(string address, CancellationToken ct)
        {
            if (SenderAddress.Normalize(address) is not { } recipient) return new(553, "5.1.3", "Not an accepted address");
            var status = await owner.Submissions.CheckAsync(owner.Identity, sender, [.. recipients, recipient], ct);
            if (status != SubmissionStatus.Accepted) return owner.Refused(status);
            recipients.Add(recipient);
            return new(250, "2.1.5", "Ok");
        }

        public async Task<SmtpReply> AcceptAsync(Stream message, CancellationToken ct)
        {
            if (!await owner.Processing.WaitAsync(ProcessingPatience, ct)) return Busy;
            try
            {
                if (!await owner.Authenticator.IsCurrentAsync(owner.Identity, MailScopes.Smtp, ct)) return Ended;
                if (message.Length > SubmissionService.MaximumMessageBytes) return Reply(SubmissionStatus.TooLarge);
                var data = new byte[message.Length];
                await message.ReadExactlyAsync(data, ct);
                var outcome = await owner.Submissions.SubmitAsync(owner.Identity, sender, recipients, data, ct);
                return outcome.Status == SubmissionStatus.Accepted
                    ? new(250, "2.0.0", $"Ok: queued as {outcome.MessageId:N}")
                    : owner.Refused(outcome.Status);
            }
            finally { owner.Processing.Release(); }
        }
    }

    private SmtpReply Refused(SubmissionStatus status)
    {
        if (status is SubmissionStatus.SendingPaused or SubmissionStatus.SendingLimit or SubmissionStatus.TooManyRecipients)
            refused?.Invoke(status);
        return Reply(status);
    }

    private MailIdentity Identity => identity;
    private IMailAuthenticator Authenticator => authenticator;
    private SubmissionService Submissions => submissions;
    private SemaphoreSlim Processing => processing;

    private static SmtpReply Reply(SubmissionStatus status) => status switch
    {
        SubmissionStatus.NotAuthorized => new(553, "5.7.1", "You may not send as this address"),
        SubmissionStatus.Author => new(550, "5.7.1", "The From header must be the envelope sender"),
        SubmissionStatus.Suppressed => new(550, "5.7.1", "This recipient is suppressed"),
        SubmissionStatus.OnHold => new(451, "4.7.1", "Sending is on hold for your organization"),
        SubmissionStatus.SendingPaused =>
            new(451, "4.7.1", "Sending is paused for your organization, contact the operator of this service"),
        SubmissionStatus.SendingLimit =>
            new(451, "4.7.1", "The sending limit of your organization is reached, try again later"),
        SubmissionStatus.TooManyRecipients => new(452, "4.5.3", "Too many recipients for one message"),
        SubmissionStatus.SubscriptionInactive =>
            new(550, "5.7.1", "Sending is not available: the subscription of your organization is not active"),
        SubmissionStatus.ServiceArchived => new(550, "5.7.1", "Sending is not available: the service of this address is archived"),
        SubmissionStatus.PrincipalLimit => new(451, "4.7.1", "Your sending limit is reached, try again later"),
        SubmissionStatus.OrganizationBusy => new(452, "4.3.1", "Your organization's sending limit is reached, try again later"),
        SubmissionStatus.TransportUnavailable => new(451, "4.3.5", "No way of sending is configured"),
        SubmissionStatus.DomainNotReady => new(451, "4.3.5", "The sending domain is not ready"),
        SubmissionStatus.Malformed => new(554, "5.6.0", "The message cannot be sent as it is written"),
        SubmissionStatus.NotAscii => new(554, "5.6.7", "Header fields must be ASCII"),
        SubmissionStatus.HeaderTooLarge => new(552, "5.3.4", "Message header too large"),
        SubmissionStatus.TooLarge => new(552, "5.3.4", "Message too large"),
        SubmissionStatus.Infected => new(554, "5.7.1", "The content is not accepted"),
        SubmissionStatus.ScanUnavailable or SubmissionStatus.ContentUnchecked =>
            new(451, "4.7.1", "The message cannot be checked now, try again later"),
        SubmissionStatus.ContentRejected =>
            new(554, "5.7.1", "The content is not accepted: it was judged spam or abuse"),
        _ => new(451, "4.3.0", "Temporary failure, try again later")
    };
}
