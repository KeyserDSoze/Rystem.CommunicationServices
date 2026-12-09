using System.Text;
using System.Text.Json;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Infrastructures.Email;
using Xunit;

namespace Rystem.CommunicationServices.Tests;

public sealed class CorrelatedDsnIntakeTests
{
    private const string Recipient="recipient@example.net";
    private const string Other="other@example.net";
    private const string Top="MIME-Version: 1.0\r\nContent-Type: multipart/report; report-type=delivery-status;\r\n boundary=synthetic-boundary\r\n\r\n";
    private const string First="--synthetic-boundary\r\nContent-Type: text/plain\r\n\r\nUntrusted human text.\r\n";
    private const string Second="--synthetic-boundary\r\nContent-Type: message/delivery-status\r\n\r\n";
    private const string End="--synthetic-boundary--\r\n";

    private static string Machine(Guid token,string address=Recipient,string action="failed",string status="5.1.1") =>
        $"Reporting-MTA: dns; relay.lab.test\r\nOriginal-Envelope-Id: {token:N}\r\n\r\nFinal-Recipient: rfc822; {address}\r\nAction: {action}\r\nStatus: {status}\r\n";
    private static byte[] Wire(Guid token,string address=Recipient,string action="failed",string status="5.1.1") =>
        Encoding.ASCII.GetBytes(Top+First+Second+Machine(token,address,action,status)+End);
    private static RelayOutcomeEvidence Evidence(Guid token,string address=Recipient,DsnAction action=DsnAction.Failed,string status="5.1.1") =>
        new(token,[new(address,action,status)]);

    [Fact]
    public void Extracts_exact_machine_part_and_ignores_human_text_and_returned_headers()
    {
        var token=Guid.NewGuid();
        var wire=Encoding.ASCII.GetBytes(Top+First+Second+Machine(token)+
            "--synthetic-boundary\r\nContent-Type: text/rfc822-headers\r\n\r\nSubject: ignored\r\n"+End);
        var bytes=new DsnMimeExtractor().ExtractMachineReport(wire);
        Assert.Equal(Encoding.ASCII.GetBytes(Machine(token)),bytes);
        var parsed=new DeliveryStatusReportParser().Parse(bytes!);
        Assert.NotNull(parsed);
        Assert.Equal(token.ToString("N"),parsed.OriginalEnvelopeId);
    }

    [Fact]
    public void Ascii_native_postfix_multipart_may_declare_outer_8bit_but_machine_must_be_seven_bit()
    {
        var token=Guid.NewGuid();
        var extractor=new DsnMimeExtractor();
        const string boundary="4XkQ2p1sGxz3dT9.1796776800/relay.lab.test";
        var top=Top.Replace("boundary=synthetic-boundary","boundary=\""+boundary+"\"",StringComparison.Ordinal)
            .Replace("MIME-Version: 1.0","MIME-Version: 1.0\r\nContent-Transfer-Encoding: 8bit",StringComparison.Ordinal);
        var first=First.Replace("synthetic-boundary",boundary,StringComparison.Ordinal)
            .Replace("Content-Type: text/plain","Content-Type: text/plain; charset=utf-8\r\nContent-Transfer-Encoding: 8bit",StringComparison.Ordinal);
        var second=Second.Replace("synthetic-boundary",boundary,StringComparison.Ordinal);
        var third="--"+boundary+"\r\nContent-Type: text/rfc822-headers\r\nContent-Transfer-Encoding: 8bit\r\n\r\nSubject: ignored\r\n";
        var end=End.Replace("synthetic-boundary",boundary,StringComparison.Ordinal);
        var machine=Machine(token);
        var wire=top+"This is a MIME-encapsulated message.\r\n\r\n"+first+second+machine+third+end;
        Assert.Equal(Encoding.ASCII.GetBytes(machine),extractor.ExtractMachineReport(Encoding.ASCII.GetBytes(wire)));
        Assert.Null(extractor.ExtractMachineReport(Encoding.UTF8.GetBytes(wire.Replace("Untrusted human text.","Non-ASCII: è",StringComparison.Ordinal))));
        foreach(var encoding in new[]{"base64","quoted-printable","binary","8bit; parameter=bad"})
            Assert.Null(extractor.ExtractMachineReport(Encoding.ASCII.GetBytes(wire.Replace("Content-Transfer-Encoding: 8bit","Content-Transfer-Encoding: "+encoding,StringComparison.Ordinal))));
        Assert.Null(extractor.ExtractMachineReport(Encoding.ASCII.GetBytes(wire.Replace("Content-Type: message/delivery-status","Content-Type: message/delivery-status\r\nContent-Transfer-Encoding: 8bit",StringComparison.Ordinal))));
        Assert.Null(extractor.ExtractMachineReport(Encoding.ASCII.GetBytes(wire.Replace("MIME-Version: 1.0","MIME-Version: 1.0\r\nContent-Transfer-Encoding: 7bit",StringComparison.Ordinal))));
    }

    [Fact]
    public void Rejects_ambiguous_malformed_or_oversized_mime()
    {
        var token=Guid.NewGuid();
        var extractor=new DsnMimeExtractor();
        foreach(var wire in new[]
        {
            Top.Replace("delivery-status","disposition-notification",StringComparison.Ordinal)+First+Second+Machine(token)+End,
            Top+First+Second+Machine(token)+Second+Machine(token)+End,
            Top+First+Second+Machine(token),
            Top+First+Second.Replace("\r\n\r\n","\r\nContent-Transfer-Encoding: base64\r\n\r\n",StringComparison.Ordinal)+Machine(token)+End,
            Top.Replace("MIME-Version: 1.0","Content-Type: text/plain",StringComparison.Ordinal)+First+Second+Machine(token)+End,
            (Top+First+Second+Machine(token)+End).Replace("\r\n","\n",StringComparison.Ordinal)
        })
            Assert.Null(extractor.ExtractMachineReport(Encoding.ASCII.GetBytes(wire)));
        Assert.Null(extractor.ExtractMachineReport(new byte[DsnMimeExtractor.MaximumWireBytes+1]));
    }

    [Fact]
    public async Task Exact_independent_evidence_and_resolved_recipient_required_before_write()
    {
        var f=new Fixture();
        var token=Guid.NewGuid();
        foreach(var evidence in new[]
        {
            Evidence(Guid.NewGuid()),Evidence(token,Other),Evidence(token,action:DsnAction.Delayed,status:"4.2.0"),
            Evidence(token,status:"5.7.1"),new RelayOutcomeEvidence(token,[new(Recipient,DsnAction.Failed,"5.1.1"),new(Recipient,DsnAction.Failed,"5.1.1")])
        })
            Assert.Equal(DsnIntakeStatus.Rejected,(await f.Intake.ApplyAsync(evidence,Wire(token),CancellationToken.None)).Status);
        Assert.Equal(0,f.Lookups);
        Assert.Empty(f.Writes);
        var success=await f.Intake.ApplyAsync(Evidence(token),Wire(token),CancellationToken.None);
        Assert.Equal(DsnIntakeStatus.Applied,success.Status);
        Assert.Equal(1,success.Result!.Recorded);
        Assert.Equal(token,f.LastToken);
        Assert.Equal((f.Tenant,f.Message,Recipient,RecipientBounceKind.Hard),Assert.Single(f.Writes));
        Assert.DoesNotContain(token.ToString(),JsonSerializer.Serialize(Evidence(token)),StringComparison.Ordinal);
        Assert.DoesNotContain(Recipient,JsonSerializer.Serialize(Evidence(token)),StringComparison.Ordinal);
    }

    [Fact]
    public async Task Missing_correlation_and_denied_write_are_not_successful_acknowledgements()
    {
        var f=new Fixture {Missing=true};
        var token=Guid.NewGuid();
        Assert.Equal(DsnIntakeStatus.CorrelationUnavailable,(await f.Intake.ApplyAsync(Evidence(token),Wire(token),CancellationToken.None)).Status);
        Assert.Empty(f.Writes);
        f.Missing=false;
        Assert.Equal(DsnIntakeStatus.Rejected,(await f.Intake.ApplyAsync(Evidence(token,Other),Wire(token,Other),CancellationToken.None)).Status);
        Assert.Empty(f.Writes);
        f.Outcome=BounceRecordStatus.Denied;
        Assert.Equal(DsnIntakeStatus.RecordsDenied,(await f.Intake.ApplyAsync(Evidence(token),Wire(token),CancellationToken.None)).Status);
        f.Outcome=BounceRecordStatus.Unchanged;
        Assert.Equal(DsnIntakeStatus.Applied,(await f.Intake.ApplyAsync(Evidence(token),Wire(token),CancellationToken.None)).Status);
    }

    private sealed class Fixture : IFeedbackCorrelationStore,IRecipientBounceStore
    {
        public Guid Tenant {get;}=Guid.NewGuid();
        public Guid Message {get;}=Guid.NewGuid();
        public Guid LastToken {get;private set;}
        public int Lookups {get;private set;}
        public bool Missing {get;set;}
        public BounceRecordStatus Outcome {get;set;}=BounceRecordStatus.Recorded;
        public List<(Guid,Guid,string,RecipientBounceKind)> Writes {get;}=[];
        public CorrelatedDsnIntake Intake {get;}
        public Fixture()
        {
            var parser=new DeliveryStatusReportParser();
            Intake=new(new DsnMimeExtractor(),parser,this,new TrustedDsnApplication(parser,new RecipientBounceService(this)));
        }
        public Task<FeedbackCorrelation?> ResolveAsync(Guid token,CancellationToken ct)
        {
            Lookups++;
            LastToken=token;
            return Task.FromResult<FeedbackCorrelation?>(Missing?null:new(Tenant,Message,[Recipient]));
        }
        public Task<BounceRecordStatus> RecordAsync(Guid tenant,Guid message,string recipient,RecipientBounceKind kind,CancellationToken ct)
        {
            Writes.Add((tenant,message,recipient,kind));
            return Task.FromResult(Outcome);
        }
    }
}
