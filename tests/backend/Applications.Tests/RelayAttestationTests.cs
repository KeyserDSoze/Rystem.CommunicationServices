using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Infrastructures.Email;
using Xunit;

namespace Rystem.CommunicationServices.Tests;

public sealed class RelayAttestationTests
{
    private static readonly DateTimeOffset Now=new(2026,12,8,10,0,0,TimeSpan.Zero);
    private const string Collector="postfix-lab";
    private const string Recipient="recipient@example.net";
    private sealed class Clock : TimeProvider { public override DateTimeOffset GetUtcNow()=>Now; }

    // Independent packet producer used only by tests. Wire protocol is documented in ADR 0064.
    internal static byte[] Packet(byte[] key,Guid token,byte[] wire,long? issued=null,string collector=Collector,
        string address=Recipient,byte action=1,string status="5.1.1")
    {
        using var buffer=new MemoryStream();
        using(var writer=new BinaryWriter(buffer,Encoding.ASCII,leaveOpen:true))
        {
            writer.Write("RYSTEM-DSN-1\0"u8);
            writer.Write((byte)collector.Length);
            writer.Write(Encoding.ASCII.GetBytes(collector));
            writer.Write(issued??Now.ToUnixTimeSeconds());
            writer.Write(Encoding.ASCII.GetBytes(token.ToString("N")));
            writer.Write((byte)1);
            writer.Write((ushort)address.Length);
            writer.Write(Encoding.ASCII.GetBytes(address));
            writer.Write(action);
            writer.Write((byte)status.Length);
            writer.Write(Encoding.ASCII.GetBytes(status));
            writer.Write((uint)wire.Length);
            writer.Write(wire);
        }
        var body=buffer.ToArray();
        return [..body,..HMACSHA256.HashData(key,body)];
    }

    internal static byte[] Wire(Guid token,string recipient=Recipient,string action="failed",string status="5.1.1")=>Encoding.ASCII.GetBytes(
        "MIME-Version: 1.0\r\nContent-Type: multipart/report; report-type=delivery-status; boundary=lab-boundary\r\n\r\n"+
        "--lab-boundary\r\nContent-Type: text/plain\r\n\r\nSynthetic report\r\n"+
        "--lab-boundary\r\nContent-Type: message/delivery-status\r\n\r\n"+
        $"Reporting-MTA: dns; relay.lab.test\r\nOriginal-Envelope-Id: {token:N}\r\n\r\n"+
        $"Final-Recipient: rfc822; {recipient}\r\nAction: {action}\r\nStatus: {status}\r\n--lab-boundary--\r\n");

    [Fact]
    public void Exact_frame_is_authenticated_and_defensively_copied()
    {
        var key=RandomNumberGenerator.GetBytes(32);
        var token=Guid.NewGuid();
        var wire=Wire(token);
        var packet=Packet(key,token,wire);
        using var verifier=new HmacRelayAttestationVerifier(Collector,key,new Clock());
        Array.Clear(key);
        var result=verifier.Verify(packet);
        Assert.NotNull(result);
        Assert.Equal(token,result.Evidence.FeedbackToken);
        Assert.Equal(new DsnRecipient(Recipient,DsnAction.Failed,"5.1.1"),Assert.Single(result.Evidence.Outcomes));
        Assert.Equal(wire,result.Wire.ToArray());
        Array.Clear(packet);
        Assert.Equal(wire,result.Wire.ToArray());
        Assert.DoesNotContain(Recipient,JsonSerializer.Serialize(result),StringComparison.Ordinal);
        Assert.DoesNotContain(token.ToString(),result.ToString(),StringComparison.Ordinal);
    }

    [Fact]
    public void Tampering_wrong_key_wrong_identity_and_malformed_frames_are_denied()
    {
        var key=RandomNumberGenerator.GetBytes(32);
        var token=Guid.NewGuid();
        var wire=Wire(token);
        using var verifier=new HmacRelayAttestationVerifier(Collector,key,new Clock());
        var valid=Packet(key,token,wire);
        foreach(var index in new[]{0,15,30,60,valid.Length-33,valid.Length-1})
        {
            var changed=(byte[])valid.Clone();
            changed[index]^=1;
            Assert.Null(verifier.Verify(changed));
        }
        Assert.Null(verifier.Verify(Packet(RandomNumberGenerator.GetBytes(32),token,wire)));
        Assert.Null(verifier.Verify(Packet(key,token,wire,collector:"other")));
        Assert.Null(verifier.Verify(Packet(key,Guid.Empty,wire)));
        Assert.Null(verifier.Verify(Packet(key,token,wire,address:"recipient@EXAMPLE.NET")));
        Assert.Null(verifier.Verify(Packet(key,token,wire,action:2)));
        Assert.Null(verifier.Verify(Packet(key,token,wire,status:"5.01.1")));
        Assert.Null(verifier.Verify(Packet(key,token,[])));
        Assert.Null(verifier.Verify(valid[..^1]));
        Assert.Null(verifier.Verify(new byte[HmacRelayAttestationVerifier.MaximumPacketBytes+1]));
        // Valid MAC over a truncated body and an unknown version must still fail closed.
        var truncated=valid[..45];
        Assert.Null(verifier.Verify((byte[])[..truncated,..HMACSHA256.HashData(key,truncated)]));
        var unknown=valid[..^32];
        unknown[11]=(byte)'9';
        Assert.Null(verifier.Verify((byte[])[..unknown,..HMACSHA256.HashData(key,unknown)]));
    }

    [Theory]
    [InlineData(-301,false)]
    [InlineData(-300,true)]
    [InlineData(0,true)]
    [InlineData(30,true)]
    [InlineData(31,false)]
    public void Attestation_freshness_is_bounded(int offset,bool expected)
    {
        var key=RandomNumberGenerator.GetBytes(32);
        var token=Guid.NewGuid();
        using var verifier=new HmacRelayAttestationVerifier(Collector,key,new Clock());
        Assert.Equal(expected,verifier.Verify(Packet(key,token,Wire(token),Now.ToUnixTimeSeconds()+offset)) is not null);
    }

    [Fact]
    public async Task Only_authenticated_matching_evidence_reaches_lookup_and_bounce_store()
    {
        var key=RandomNumberGenerator.GetBytes(32);
        var token=Guid.NewGuid();
        using var verifier=new HmacRelayAttestationVerifier(Collector,key,new Clock());
        var store=new Stub();
        var parser=new DeliveryStatusReportParser();
        var intake=new AuthenticatedDsnIntake(verifier,new CorrelatedDsnIntake(new DsnMimeExtractor(),parser,store,
            new TrustedDsnApplication(parser,new RecipientBounceService(store))));
        var packet=Packet(key,token,Wire(token));
        var forged=(byte[])packet.Clone();
        forged[^1]^=1;
        Assert.Equal(DsnIntakeStatus.Rejected,(await intake.ApplyAsync(forged,CancellationToken.None)).Status);
        Assert.Equal(DsnIntakeStatus.Rejected,(await intake.ApplyAsync(Packet(key,token,Wire(token),status:"5.7.1"),CancellationToken.None)).Status);
        Assert.Equal(0,store.Lookups);
        Assert.Equal(0,store.Writes);
        var first=await intake.ApplyAsync(packet,CancellationToken.None);
        Assert.Equal(DsnIntakeStatus.Applied,first.Status);
        Assert.Equal(1,first.Result!.Recorded);
        var replay=await intake.ApplyAsync(packet,CancellationToken.None);
        Assert.Equal(DsnIntakeStatus.Applied,replay.Status);
        Assert.Equal(1,replay.Result!.Unchanged);
        Assert.Equal(2,store.Lookups);
        Assert.Equal(2,store.Writes);
    }

    private sealed class Stub : IFeedbackCorrelationStore,IRecipientBounceStore
    {
        private readonly Guid tenant=Guid.NewGuid(),message=Guid.NewGuid();
        public int Lookups {get;private set;}
        public int Writes {get;private set;}
        public Task<FeedbackCorrelation?> ResolveAsync(Guid token,CancellationToken ct)
        {
            Lookups++;
            return Task.FromResult<FeedbackCorrelation?>(new(tenant,message,[Recipient]));
        }
        public Task<BounceRecordStatus> RecordAsync(Guid tenantId,Guid messageId,string recipient,RecipientBounceKind kind,CancellationToken ct)
        {
            Assert.Equal(tenant,tenantId);
            Assert.Equal(message,messageId);
            Assert.Equal(Recipient,recipient);
            Assert.Equal(RecipientBounceKind.Hard,kind);
            return Task.FromResult(++Writes==1?BounceRecordStatus.Recorded:BounceRecordStatus.Unchanged);
        }
    }
}
