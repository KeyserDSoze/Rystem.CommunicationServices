using System.Text;
using Rystem.CommunicationServices.Business.Mail.Mailboxes;
using Rystem.CommunicationServices.Domains.Mail;
using Rystem.CommunicationServices.Domains.Mail.Auth;
using Rystem.CommunicationServices.Domains.Mail.Mailboxes;
using Rystem.CommunicationServices.Domains.Mail.Smtp;

namespace Rystem.CommunicationServices.Business.Mail.Inbound;

/// <param name="Postmaster">The address "&lt;Postmaster&gt;" without a domain stands for.</param>
public sealed record MailboxMailOptions(string HostName, string Postmaster)
{
    /// <summary>Messages being judged and stored at once; more wait, then try again later.</summary>
    public int ConcurrentMessages { get; init; } = 32;
}

/// <summary>Mail for hosted mailboxes (004 Full mode). Return-path addresses of 002 come first. Success is answered
/// only after the content is stored and the delivery committed; every refusal happens in the session (004-FR-014).
/// </summary>
public sealed class MailboxMailHandler(IFeedbackReportHandler feedback, IInboundStore store, IContentStore content,
    IContentScanner scanner, ISenderAuthentication authentication, DnsBlockList blockList, MailboxMailOptions options,
    TimeProvider time) : IInboundMailHandler
{
    private const int MaximumHeaderBytes = 256 * 1024 + 4;
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);
    private readonly SemaphoreSlim judging = new(options.ConcurrentMessages);

    public Task<InboundStart> BeginAsync(InboundEnvelope envelope, CancellationToken ct) =>
        Task.FromResult(new InboundStart(new(250, "2.1.0", "Ok"), new Transaction(this, envelope)));

    private static SmtpReply Accepted => new(250, "2.0.0", "Ok");
    private static SmtpReply Later => new(451, "4.3.0", "Temporary failure, try again later");
    private static SmtpReply Separately => new(452, "4.5.3", "Send the other recipients separately");
    private static SmtpReply TooLarge => new(552, "5.3.4", "Message too large");
    private static SmtpReply Refused => new(550, "5.7.1", "Message refused");

    private sealed class Transaction(MailboxMailHandler handler, InboundEnvelope envelope) : IInboundTransaction
    {
        private readonly List<string> recipients = [];
        private string? report;
        private Guid tenant;
        private InboundPolicy? policy;
        private bool? listed;

        public async Task<SmtpReply> AddRecipientAsync(string address, CancellationToken ct)
        {
            if (await handler.Feedback.AcceptsRecipientAsync(address, ct))
            {
                if (report is not null || recipients.Count > 0) return Separately;
                report = address;
                return new(250, "2.1.5", "Ok");
            }
            if (report is not null) return Separately;
            var target = address.Equals("postmaster", StringComparison.OrdinalIgnoreCase) ? handler.Options.Postmaster : address;
            var found = await handler.Store.ResolveAsync(target, ct);
            switch (found.Status)
            {
                case RecipientStatus.NotHosted: return new(550, "5.7.1", "Relaying denied");
                case RecipientStatus.Unknown: return new(550, "5.1.1", "No such recipient");
                case RecipientStatus.Disabled: return new(550, "5.2.1", "Mailbox disabled");
                case RecipientStatus.OverQuota: return new(452, "4.2.2", "Mailbox full");
                case RecipientStatus.Accepted: break;
                default: return Later;
            }
            if (policy is not null && found.TenantId != tenant) return Separately;
            listed ??= await handler.BlockList.IsListedAsync(envelope.ClientAddress, ct);
            var local = target.Split('@')[0].Split('+')[0];
            if (listed.Value && !RecipientAddress.IsReserved(local.ToLowerInvariant()))
                return new(550, "5.7.1", "Your address is on a blocklist");
            var rules = policy ?? await handler.Store.ReadPolicyAsync(found.TenantId, ct);
            if (envelope.DeclaredSize > rules.MaximumMessageBytes) return TooLarge;
            (tenant, policy) = (found.TenantId, rules);
            recipients.Add(target.ToLowerInvariant());
            return new(250, "2.1.5", "Ok");
        }

        public async Task<SmtpReply> AcceptAsync(Stream message, CancellationToken ct)
        {
            if (report is not null)
                return FeedbackMailHandler.Reply(await handler.Feedback.HandleAsync(report, message, ct));
            if (!await handler.Judging.WaitAsync(Patience, ct)) return Later;
            try { return await DeliverAsync(message, policy!, ct); }
            catch (ContentUnavailableException) { return Later; }
            finally { handler.Judging.Release(); }
        }

        private async Task<SmtpReply> DeliverAsync(Stream message, InboundPolicy rules, CancellationToken ct)
        {
            if (message.Length > rules.MaximumMessageBytes) return TooLarge;
            var header = new byte[(int)Math.Min(MaximumHeaderBytes, message.Length)];
            message.Position = 0;
            await message.ReadExactlyAsync(header, ct);
            var fields = TraceHeaders.Fields(header);
            if (TraceHeaders.Loops(fields, recipients)) return new(554, "5.4.6", "Mail loop");

            var sender = await handler.Authentication.VerifyAsync(message, envelope.ClientAddress, envelope.ClientName,
                envelope.Sender, ct);
            if (sender.FromDomain is null) return new(554, "5.6.0", "Exactly one From address is required");
            if (sender.TemporaryError) return new(451, "4.4.3", "The sender could not be checked, try again later");
            var failed = sender.Dmarc == DmarcOutcome.Fail;
            if (failed && sender.Requested == DmarcPolicy.Reject && !rules.DmarcRejectToJunk)
                return new(550, "5.7.1", "Refused by the policy of the sender domain");

            if (rules.ScanRequired)
            {
                message.Position = 0;
                switch (await handler.Scanner.ScanAsync(message, ct))
                {
                    case ContentScanOutcome.Clean: break;
                    case ContentScanOutcome.Infected: return Refused;
                    default: return new(451, "4.7.1", "The message cannot be checked now, try again later");
                }
            }

            var judgement = SpamScore.Judge(new(sender.Spf, sender.DkimDomains.Count > 0, sender.DkimFailed, failed,
                listed == true, SpamScore.BadGreeting(envelope.ClientName, handler.Options.HostName), sender.NoReverseDns,
                sender.RiskyAttachment, Named(rules.BlockedSenders, sender, proven: false),
                Named(rules.AllowedSenders, sender, proven: true)));
            if (judgement.Disposition == SpamDisposition.Refuse) return Refused;
            var junk = judgement.Disposition == SpamDisposition.Junk || failed && sender.Requested != DmarcPolicy.None;

            var spf = sender.Spf switch
            {
                SpfVerdict.Pass => "pass", SpfVerdict.Fail => "fail", SpfVerdict.SoftFail => "softfail",
                SpfVerdict.Neutral => "neutral", SpfVerdict.TemporaryError => "temperror",
                SpfVerdict.PermanentError => "permerror", _ => "none"
            };
            var dkim = sender.DkimDomains.Count > 0 ? "pass" : sender.DkimFailed ? "fail" : "none";
            var dmarc = sender.Dmarc switch { DmarcOutcome.Pass => "pass", DmarcOutcome.Fail => "fail", _ => "none" };

            var id = Guid.NewGuid();
            switch (await handler.Store.ReserveAsync(tenant, id, ct))
            {
                case ContentReservation.Reserved: break;
                case ContentReservation.RateLimited: return new(451, "4.7.1", "Too many messages now, try again later");
                default: return Later;
            }
            var added = Encoding.ASCII.GetBytes(TraceHeaders.ReturnPath(envelope.Sender) +
                TraceHeaders.Received(envelope.ClientName, envelope.ClientAddress, handler.Options.HostName, envelope.Secured,
                    envelope.SessionId, handler.Time.GetUtcNow()) +
                TraceHeaders.AuthenticationResults(handler.Options.HostName, spf, sender.SpfDomain, dkim, sender.DkimDomains,
                    dmarc, sender.FromDomain));
            using var delivered = new DeliveredMessage(added, message, fields
                .Where(x => TraceHeaders.ClaimsAuthority(x, handler.Options.HostName))
                .Select(x => ((long)x.Offset, (long)x.Length)));
            var reference = await handler.Content.PutAsync(new(tenant, id), delivered, delivered.Length, ct);
            delivered.Position = 0;
            return await handler.Store.DeliverAsync(reference, recipients, delivered,
                new(junk, spf, dkim, dmarc, rules.ScanRequired), ct) ? Accepted : Later;
        }

        // A block applies to any name the message goes by; an allow only to one it has proven.
        private bool Named(IReadOnlyList<string> rules, SenderVerdicts sender, bool proven)
        {
            bool Matches(string? address, string? domain) => rules.Any(x => x.Contains('@')
                ? string.Equals(x, address, StringComparison.OrdinalIgnoreCase)
                : string.Equals(x, domain, StringComparison.OrdinalIgnoreCase));
            var at = envelope.Sender.LastIndexOf('@');
            var envelopeDomain = at < 0 ? null : envelope.Sender[(at + 1)..];
            var author = !proven || sender.Dmarc == DmarcOutcome.Pass ||
                sender.DkimDomains.Contains(sender.FromDomain!, StringComparer.OrdinalIgnoreCase);
            var path = !proven || sender.Spf == SpfVerdict.Pass;
            return author && Matches(sender.FromAddress, sender.FromDomain) || path && Matches(envelope.Sender, envelopeDomain);
        }
    }

    private IFeedbackReportHandler Feedback => feedback;
    private IInboundStore Store => store;
    private IContentStore Content => content;
    private IContentScanner Scanner => scanner;
    private ISenderAuthentication Authentication => authentication;
    private DnsBlockList BlockList => blockList;
    private MailboxMailOptions Options => options;
    private TimeProvider Time => time;
    private SemaphoreSlim Judging => judging;
}
