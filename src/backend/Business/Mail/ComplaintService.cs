using Rystem.CommunicationServices.Domains.Mail;

namespace Rystem.CommunicationServices.Business.Mail;

/// <summary>Reads a complaint report. It proves nothing about who wrote it.</summary>
public interface IAbuseReportReader
{
    /// <returns>Null when the message is not a report of abuse.</returns>
    Task<AbuseReport?> ReadAsync(Stream message, CancellationToken ct);
}

public enum FeedbackSignature { Trusted, Untrusted, Unavailable }

/// <param name="Signer">The listed domain whose signature is valid.</param>
/// <param name="Claimed">The domains the message names as signers, valid or not.</param>
public sealed record FeedbackSignatureResult(FeedbackSignature Status, string? Signer, IReadOnlyList<string> Claimed);

/// <summary>Whether a report carries a valid signature of one of the providers the operator named.</summary>
public interface IFeedbackSignatureVerifier
{
    Task<FeedbackSignatureResult> VerifyAsync(Stream message, IReadOnlyList<FeedbackProvider> allowed,
        CancellationToken ct);
}

/// <param name="BounceHost">Null until the platform has one.</param>
public sealed record ComplaintPolicy(string? BounceHost, IReadOnlyList<FeedbackProvider> Providers);

/// <summary>What identifies the reported message and recipient. The database decides what may change.</summary>
public sealed record ComplaintCorrelation(Guid? Token, string? TokenHost, Guid? MessageId, string? MessageDomain,
    IReadOnlyList<string> Recipients, string? FromDomain, string Signer)
{
    public override string ToString() => "ComplaintCorrelation [redacted]";
}

public interface IComplaintStore
{
    Task<ComplaintPolicy> ReadPolicyAsync(CancellationToken ct);
    Task<FeedbackRecordStatus> RecordComplaintAsync(ComplaintCorrelation complaint, CancellationToken ct);
}

public enum ComplaintAnswer { Recorded, Repeated, NoMatch, NotSigned, NotAReport }

/// <summary>Told what happened to each complaint report, for logs and counters: never an address or content.</summary>
public interface IComplaintObserver
{
    void Answered(ComplaintAnswer answer, IReadOnlyList<string> signers);
}

/// <summary>Spam complaints of mailbox providers (002-FR-048). A report changes something only when a provider the
/// operator named signed it, and only about mail the platform itself handed over.</summary>
public sealed class ComplaintService(IComplaintStore store, IAbuseReportReader reader,
    IFeedbackSignatureVerifier signatures, IComplaintObserver observer)
{
    /// <summary>Reports are small; a larger one is not read.</summary>
    public const int MaximumBytes = 10 * 1024 * 1024;

    public async Task<bool> AcceptsHostAsync(string host, CancellationToken ct) =>
        (await store.ReadPolicyAsync(ct)).BounceHost == host;

    /// <param name="token">The return-path token the report was addressed to, when it came there.</param>
    /// <param name="message">Readable and seekable.</param>
    public async Task<FeedbackResult> HandleAsync(Guid? token, string? tokenHost, Stream message, CancellationToken ct)
    {
        message.Position = 0;
        if (message.Length > MaximumBytes || await reader.ReadAsync(message, ct) is not { } report)
            return Answer(ComplaintAnswer.NotAReport, []);
        var policy = await store.ReadPolicyAsync(ct);
        message.Position = 0;
        var signature = await signatures.VerifyAsync(message, policy.Providers, ct);
        if (signature.Status == FeedbackSignature.Unavailable) return FeedbackResult.Retry;
        if (signature.Status != FeedbackSignature.Trusted || signature.Signer is not { } signer)
            return Answer(ComplaintAnswer.NotSigned, signature.Claimed);

        // The address the report came to is the most reliable: then what the report quotes of the envelope.
        if (token is null)
            foreach (var path in report.ReturnPaths)
                if (ReturnPathAddress.TryRead(path, out var found, out var host) && found != Guid.Empty)
                {
                    (token, tokenHost) = (found, host);
                    break;
                }
        Guid? id = null;
        string? domain = null;
        if (AbuseReport.TryReadMessageId(report.MessageId, out var messageId, out var messageDomain))
            (id, domain) = (messageId, messageDomain);
        if (token is null && id is null) return Answer(ComplaintAnswer.NoMatch, [signer]);

        return await store.RecordComplaintAsync(new(token, tokenHost, id, domain, report.Recipients, report.FromDomain,
                signer), ct) switch
        {
            FeedbackRecordStatus.Recorded => Answer(ComplaintAnswer.Recorded, [signer]),
            FeedbackRecordStatus.Unchanged => Answer(ComplaintAnswer.Repeated, [signer]),
            FeedbackRecordStatus.NotYet => FeedbackResult.Retry,
            _ => Answer(ComplaintAnswer.NoMatch, [signer])
        };
    }

    private FeedbackResult Answer(ComplaintAnswer answer, IReadOnlyList<string> signers)
    {
        observer.Answered(answer, signers);
        return answer is ComplaintAnswer.Recorded or ComplaintAnswer.Repeated
            ? FeedbackResult.Applied : FeedbackResult.Ignored;
    }
}
