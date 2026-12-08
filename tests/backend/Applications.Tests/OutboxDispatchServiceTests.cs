using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Domains.Email;
using Xunit;

namespace Rystem.CommunicationServices.Tests;

public sealed class OutboxDispatchServiceTests
{
    [Fact]
    public async Task Only_confirmed_begin_sends_exact_signed_message_and_records_acceptance()
    {
        var f=new Fixture();
        Assert.Equal(DispatchCycleResult.AcceptedRecorded,await f.Run());
        Assert.Equal(new[]{"claim","compose","sign","begin","send","Accepted"},f.Events);
        Assert.NotNull(f.Sent);
        Assert.Same(f.Signed!.Email.Envelope,f.Sent.Envelope);
        Assert.Equal(f.Signed.Email.CopyMime(),f.Sent.CopyMime());
        Assert.Equal(f.FeedbackToken,f.Sent.FeedbackToken);
        Assert.DoesNotContain(f.FeedbackToken.ToString(),System.Text.Json.JsonSerializer.Serialize(f.Sent),StringComparison.Ordinal);
        Assert.Equal(f.Signed.Revision,f.BegunRevision);
    }

    [Fact]
    public async Task Idle_has_no_side_effects()
    {
        var f=new Fixture {Empty=true};
        Assert.Equal(DispatchCycleResult.Idle,await f.Run());
        Assert.Equal(new[]{"claim"},f.Events);
    }

    [Theory]
    [InlineData("compose-null","PermanentFailure",DispatchCycleResult.PermanentFailureRecorded)]
    [InlineData("compose-foreign","PermanentFailure",DispatchCycleResult.PermanentFailureRecorded)]
    [InlineData("sign-null","Retry",DispatchCycleResult.RetryRecorded)]
    [InlineData("sign-throws","Retry",DispatchCycleResult.RetryRecorded)]
    [InlineData("sign-foreign","Retry",DispatchCycleResult.RetryRecorded)]
    [InlineData("revision-foreign","Retry",DispatchCycleResult.RetryRecorded)]
    public async Task Preparation_failures_never_begin_or_send(string fault,string completion,DispatchCycleResult expected)
    {
        var f=new Fixture {Fault=fault};
        Assert.Equal(expected,await f.Run());
        Assert.Equal(completion,f.Events[^1]);
        Assert.DoesNotContain("begin",f.Events);
        Assert.DoesNotContain("send",f.Events);
    }

    [Theory]
    [InlineData(true,DispatchCycleResult.RetryRecorded)]
    [InlineData(false,DispatchCycleResult.NotStarted)]
    public async Task Denied_begin_never_sends_and_retry_is_compare_and_set(bool complete,DispatchCycleResult expected)
    {
        var f=new Fixture {Fault="begin-denied",Complete=complete};
        Assert.Equal(expected,await f.Run());
        Assert.Equal(new[]{"claim","compose","sign","begin","Retry"},f.Events);
    }

    [Fact]
    public async Task Ambiguous_begin_leaves_recovery_without_send_or_retry()
    {
        var f=new Fixture {Fault="begin-throws"};
        Assert.Equal(DispatchCycleResult.RecoveryRequired,await f.Run());
        Assert.Equal(new[]{"claim","compose","sign","begin"},f.Events);
    }

    [Theory]
    [InlineData("send-throws")]
    [InlineData("send-unknown")]
    [InlineData("send-invalid")]
    public async Task Post_begin_failure_never_retries(string fault)
    {
        var f=new Fixture {Fault=fault};
        Assert.Equal(DispatchCycleResult.UncertainRecorded,await f.Run());
        Assert.Equal(new[]{"claim","compose","sign","begin","send","Uncertain"},f.Events);
    }

    [Fact]
    public async Task Cancellation_after_begin_prevents_send_and_attempts_independent_completion()
    {
        using var cts=new CancellationTokenSource();
        var f=new Fixture {CancelAfterBegin=cts};
        Assert.Equal(DispatchCycleResult.UncertainRecorded,await f.Run(cts.Token));
        Assert.Equal(new[]{"claim","compose","sign","begin","Uncertain"},f.Events);
    }

    [Theory]
    [InlineData("completion-throws")]
    [InlineData("completion-denied")]
    public async Task Completion_failure_never_resends_or_changes_outcome(string fault)
    {
        var f=new Fixture {Fault=fault};
        Assert.Equal(DispatchCycleResult.RecoveryRequired,await f.Run());
        Assert.Equal(new[]{"claim","compose","sign","begin","send","Accepted"},f.Events);
    }

    private sealed class Fixture : IOutboxWorkerStore,IEmailMimeComposer,IOutboxDkimSigner,IEmailTransport
    {
        private readonly DomainAdmissionPolicy policy=new(allowTestDomains:true);
        private readonly OutboxLease lease;
        public List<string> Events {get;}=[];
        public string? Fault {get;init;}
        public bool Empty {get;init;}
        public bool Complete {get;init;}=true;
        public CancellationTokenSource? CancelAfterBegin {get;init;}
        public SignedOutboundEmail? Signed {get;private set;}
        public OutboundEmail? Sent {get;private set;}
        public DkimHandoffRevision? BegunRevision {get;private set;}

        public Fixture()
        {
            var tenant=Guid.NewGuid();
            var sender=Guid.NewGuid();
            var fence=new ApiKeySendFence(tenant,Guid.NewGuid(),sender,Guid.NewGuid(),"sender@mail.test",
                "mail.test",0,0,0,null,null);
            var submission=EmailSubmission.TryCreate(sender,fence.Address,["recipient@example.org"],"Subject","Body","dispatch")!;
            lease=new(new(tenant,Guid.NewGuid(),Guid.NewGuid()),DateTimeOffset.UtcNow.AddMinutes(2),1,fence,submission);
        }

        public Task<DispatchCycleResult> Run(CancellationToken ct=default) =>
            new OutboxDispatchService(new OutboxWorkerLifecycle(this,policy),this,this,this,policy,TimeProvider.System).RunOnceAsync(ct);

        public Task<OutboxLease?> ClaimAsync(CancellationToken ct)
        {
            Events.Add("claim");
            return Task.FromResult<OutboxLease?>(Empty?null:lease);
        }

        public OutboundEmail? Compose(OutboxLease value,DateTimeOffset date)
        {
            Events.Add("compose");
            Assert.Same(lease,value);
            if(Fault=="compose-null") return null;
            return new(Envelope(Fault=="compose-foreign"),[1]);
        }

        public Task<SignedOutboundEmail?> SignAsync(OutboxLease value,OutboundEmail unsigned,CancellationToken ct)
        {
            Events.Add("sign");
            Assert.Same(lease,value);
            if(Fault=="sign-throws") throw new InvalidOperationException();
            if(Fault=="sign-null") return Task.FromResult<SignedOutboundEmail?>(null);
            var revision=new DkimHandoffRevision(Fault=="revision-foreign"?Guid.NewGuid():lease.Fence.TenantId,
                lease.Fence.DomainId,Guid.NewGuid(),0,1);
            Signed=new(Fault=="sign-foreign"?new(Envelope(true),[2]):unsigned.WithSignedMime([2]),revision);
            return Task.FromResult<SignedOutboundEmail?>(Signed);
        }

        public Guid FeedbackToken {get;}=Guid.NewGuid();

        public Task<Guid?> BeginHandoffAsync(OutboxLeaseReference reference,DkimHandoffRevision revision,CancellationToken ct)
        {
            Events.Add("begin");
            Assert.Equal(lease.Reference,reference);
            BegunRevision=revision;
            if(Fault=="begin-throws") throw new InvalidOperationException();
            CancelAfterBegin?.Cancel();
            return Task.FromResult<Guid?>(Fault=="begin-denied"?null:FeedbackToken);
        }

        public Task<EmailTransportOutcome> SendAsync(OutboundEmail signedEmail,CancellationToken ct)
        {
            Events.Add("send");
            Sent=signedEmail;
            if(Fault=="send-throws") throw new InvalidOperationException();
            return Task.FromResult(Fault=="send-unknown"?EmailTransportOutcome.Uncertain:
                Fault=="send-invalid"?(EmailTransportOutcome)99:EmailTransportOutcome.Accepted);
        }

        public Task<bool> CompleteAsync(OutboxLeaseReference reference,OutboxCompletion completion,CancellationToken ct)
        {
            Events.Add(completion.ToString());
            Assert.Equal(lease.Reference,reference);
            Assert.True(ct.CanBeCanceled);
            Assert.False(ct.IsCancellationRequested);
            if(Fault=="completion-throws") throw new InvalidOperationException();
            return Task.FromResult(Complete && Fault!="completion-denied");
        }

        private OutboundEnvelope Envelope(bool foreign) => OutboundEnvelope.TryCreate(foreign
            ?lease with {Reference=lease.Reference with {MessageId=Guid.NewGuid()}}:lease,policy)!;
    }
}
