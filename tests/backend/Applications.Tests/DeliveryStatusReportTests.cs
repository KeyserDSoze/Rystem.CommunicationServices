using System.Text;
using System.Text.Json;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Infrastructures.Email;
using Xunit;

namespace Rystem.CommunicationServices.Tests;

public sealed class DeliveryStatusReportTests
{
    private const string Header="Reporting-MTA: dns; relay.lab.test\r\n\r\n";
    private const string Address="recipient@example.net";
    private static byte[] Report(params string[] groups)=>Encoding.ASCII.GetBytes(Header+string.Join("\r\n\r\n",groups)+"\r\n");
    private static string Recipient(string address=Address,string action="failed",string status="5.1.1") =>
        $"Final-Recipient: rfc822; {address}\r\nAction: {action}\r\nStatus: {status}";
    private static TrustedDsnCorrelation Context(params string[] recipients)=>new(Guid.NewGuid(),Guid.NewGuid(),recipients);

    [Theory]
    [InlineData("failed","5.1.1",2)]
    [InlineData("delayed","4.2.0",1)]
    [InlineData("failed","5.7.1",0)]
    [InlineData("failed","5.2.2",0)]
    [InlineData("failed","4.4.7",0)]
    [InlineData("delivered","2.0.0",0)]
    [InlineData("relayed","2.0.0",0)]
    [InlineData("expanded","2.0.0",0)]
    public async Task Only_recipient_nonexistence_and_delay_are_recorded(string action,string status,int expected)
    {
        var store=new Stub();
        var context=Context(Address);
        var result=await Application(store).ApplyAsync(context,Report(Recipient(action:action,status:status)),CancellationToken.None);
        Assert.True(result.Valid);
        if(expected==0)
        {
            Assert.Empty(store.Calls);
            Assert.Equal(1,result.Ignored);
        }
        else
        {
            var call=Assert.Single(store.Calls);
            Assert.Equal((context.TenantId,context.MessageId,Address,(RecipientBounceKind)expected),call);
            Assert.Equal(1,result.Recorded);
        }
    }

    [Theory]
    [InlineData("Final-Recipient: rfc822; other@example.net")]
    [InlineData("Original-Recipient: rfc822; other@example.net")]
    [InlineData("Status: 5.7.1")]
    [InlineData("Action: delivered")]
    [InlineData(" invalid-fold")]
    public async Task Ambiguous_group_rejects_entire_report_before_any_write(string extra)
    {
        var store=new Stub();
        var result=await Application(store).ApplyAsync(Context(Address,"second@example.net"),
            Report(Recipient(),Recipient("second@example.net")+"\r\n"+extra),CancellationToken.None);
        Assert.False(result.Valid);
        Assert.Empty(store.Calls);
    }

    [Fact]
    public async Task Correlation_requires_exact_recipient_membership_and_no_duplicate_recipient_groups()
    {
        var store=new Stub();
        var service=Application(store);
        foreach(var bytes in new[]
        {
            Report(Recipient(),Recipient("outsider@example.net")),
            Report(Recipient(),Recipient()),
            Report(Recipient("Recipient@example.net")),
            Report(Recipient(action:"delayed",status:"5.1.1")),
            Report(Recipient(status:"5.01.1")),
            Report(Recipient().Replace("rfc822","x400",StringComparison.Ordinal))
        })
            Assert.False((await service.ApplyAsync(Context(Address),bytes,CancellationToken.None)).Valid);
        Assert.Empty(store.Calls);
    }

    [Fact]
    public async Task Report_envelope_id_is_only_a_consistency_check_not_correlation()
    {
        var store=new Stub();
        var context=Context(Address);
        var report=Encoding.ASCII.GetBytes("Reporting-MTA: dns; relay.lab.test\r\nOriginal-Envelope-Id: trusted-id\r\n\r\n"+
            Recipient()+"\r\n");
        Assert.False((await Application(store).ApplyAsync(context,report,CancellationToken.None)).Valid);
        Assert.Empty(store.Calls);
        Assert.True((await Application(store).ApplyAsync(context with {OriginalEnvelopeId="trusted-id"},report,CancellationToken.None)).Valid);
        Assert.Single(store.Calls);
    }

    [Fact]
    public async Task Diagnostics_cannot_upgrade_failure_and_results_preserve_store_denial_and_hold()
    {
        var store=new Stub {Outcome=BounceRecordStatus.RecordedWithTenantHold};
        var result=await Application(store).ApplyAsync(Context(Address,"second@example.net"),
            Report(Recipient()+"\r\nDiagnostic-Code: smtp; 550 ignored text",
                Recipient("second@example.net",status:"5.7.1")+"\r\nDiagnostic-Code: smtp; 550 5.1.1 user unknown"),
            CancellationToken.None);
        Assert.Equal(new DsnApplyResult(true,Held:1,Ignored:1),result);
        Assert.Single(store.Calls);
        store.Outcome=BounceRecordStatus.Denied;
        Assert.Equal(new DsnApplyResult(true,Denied:1),await Application(store).ApplyAsync(Context(Address),
            Report(Recipient()),CancellationToken.None));
        store.Outcome=BounceRecordStatus.Unchanged;
        Assert.Equal(new DsnApplyResult(true,Unchanged:1),await Application(store).ApplyAsync(Context(Address),
            Report(Recipient()),CancellationToken.None));
    }

    [Theory]
    [InlineData("rfc822;recipient@example.net")]
    [InlineData("rfc822; recipient@example.net")]
    public void Native_postfix_original_recipient_preserves_exact_orcpt_address(string original)
    {
        var parser=new DeliveryStatusReportParser();
        var report=parser.Parse(Report(Recipient()+"\r\nOriginal-Recipient: "+original));
        Assert.NotNull(report);
        Assert.Equal(new DsnRecipient(Address,DsnAction.Failed,"5.1.1"),Assert.Single(report.Recipients));
        Assert.Null(parser.Parse(Report(Recipient()+"\r\nOriginal-Recipient: rfc822;Recipient@example.net")));
        Assert.Null(parser.Parse(Report(Recipient()+"\r\nOriginal-Recipient: rfc822;other@example.net")));
        Assert.Null(parser.Parse(Report(Recipient()+"\r\nOriginal-Recipient: "+original+"\r\nOriginal-Recipient: "+original)));
    }

    [Fact]
    public void Parser_rejects_overlong_noncanonical_and_excess_recipient_reports()
    {
        var parser=new DeliveryStatusReportParser();
        Assert.Null(parser.Parse(new byte[DeliveryStatusReportParser.MaximumReportBytes+1]));
        Assert.Null(parser.Parse(Encoding.ASCII.GetBytes(Header.Replace("\r\n","\n",StringComparison.Ordinal)+Recipient()+"\n")));
        Assert.Null(parser.Parse(Report(Recipient()+"\r\nDiagnostic-Code: "+new string('x',1000))));
        Assert.Null(parser.Parse(Report(Enumerable.Range(1,21).Select(i=>Recipient($"r{i}@example.net")).ToArray())));
        Assert.Null(parser.Parse(Report(Recipient()+"\r\nX-Test: \0")));
        var valid=parser.Parse(Report(Recipient()+"\r\nOriginal-Recipient: RFC822; recipient@EXAMPLE.NET"));
        Assert.NotNull(valid);
        Assert.DoesNotContain(Address,JsonSerializer.Serialize(valid),StringComparison.Ordinal);
        Assert.DoesNotContain(Address,valid.ToString(),StringComparison.Ordinal);
        Assert.DoesNotContain(Address,JsonSerializer.Serialize(Context(Address)),StringComparison.Ordinal);
    }

    private static TrustedDsnApplication Application(Stub store)=>new(new DeliveryStatusReportParser(),new RecipientBounceService(store));

    private sealed class Stub : IRecipientBounceStore
    {
        public BounceRecordStatus Outcome {get;set;}=BounceRecordStatus.Recorded;
        public List<(Guid,Guid,string,RecipientBounceKind)> Calls {get;}=[];
        public Task<BounceRecordStatus> RecordAsync(Guid tenantId,Guid messageId,string recipient,RecipientBounceKind kind,CancellationToken ct)
        {
            Calls.Add((tenantId,messageId,recipient,kind));
            return Task.FromResult(Outcome);
        }
    }
}
