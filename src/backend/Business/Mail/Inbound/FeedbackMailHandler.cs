using Rystem.CommunicationServices.Domains.Mail.Smtp;

namespace Rystem.CommunicationServices.Business.Mail.Inbound;

/// <summary>The bounce-only listener (004, FeedbackOnly): it accepts what the report handler of 002 accepts and
/// answers what that handler has durably done. It reads no report, correlates nothing and keeps nothing.</summary>
public sealed class FeedbackMailHandler(IFeedbackReportHandler feedback) : IInboundMailHandler
{
    public Task<InboundStart> BeginAsync(InboundEnvelope envelope, CancellationToken ct) =>
        Task.FromResult(new InboundStart(new(250, "2.1.0", "Ok"), new Transaction(feedback)));

    private sealed class Transaction(IFeedbackReportHandler feedback) : IInboundTransaction
    {
        private string recipient = "";

        public async Task<SmtpReply> AddRecipientAsync(string address, CancellationToken ct)
        {
            if (!await feedback.AcceptsRecipientAsync(address, ct)) return new(550, "5.1.1", "No such recipient");
            recipient = address;
            return new(250, "2.1.5", "Ok");
        }

        public async Task<SmtpReply> AcceptAsync(Stream message, CancellationToken ct) =>
            Reply(await feedback.HandleAsync(recipient, message, ct));
    }

    internal static SmtpReply Reply(FeedbackResult result) => result switch
    {
        FeedbackResult.Applied or FeedbackResult.Ignored => new(250, "2.0.0", "Ok"),
        FeedbackResult.Rejected => new(550, "5.7.1", "Message refused"),
        _ => new(451, "4.3.0", "Temporary failure, try again later")
    };
}
