using System.Security.Cryptography;
using System.Net.Sockets;
using Rystem.CommunicationServices.Applications.Email;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Infrastructures.Email;
using Xunit;

namespace Rystem.CommunicationServices.Tests;

public sealed class DsnCollectorPrimitivesTests
{
    private const string Collector="postfix-lab";
    private const string Recipient="recipient@example.net";
    private static readonly DateTimeOffset Now=new(2026,12,8,10,0,0,TimeSpan.Zero);
    private sealed class Clock : TimeProvider { public override DateTimeOffset GetUtcNow()=>Now; }

    [Fact]
    public void Producer_matches_independent_v1_fixture_and_verifies()
    {
        var key=RandomNumberGenerator.GetBytes(32);
        var token=Guid.NewGuid();
        var wire=RelayAttestationTests.Wire(token);
        var expected=RelayAttestationTests.Packet(key,token,wire,Now.ToUnixTimeSeconds(),Collector);
        using var producer=new HmacRelayAttestationProducer(Collector,key,new Clock());
        using var verifier=new HmacRelayAttestationVerifier(Collector,key,new Clock());
        Array.Clear(key);
        var packet=producer.Create(new(token,[new(Recipient,DsnAction.Failed,"5.1.1")]),wire);
        Assert.NotNull(packet);
        Assert.Equal(expected,packet);
        var verified=verifier.Verify(packet);
        Assert.NotNull(verified);
        Assert.Equal(wire,verified.Wire.ToArray());
        Assert.Equal(token,verified.Evidence.FeedbackToken);
        Assert.Equal(new DsnRecipient(Recipient,DsnAction.Failed,"5.1.1"),Assert.Single(verified.Evidence.Outcomes));
        Array.Clear(wire);
        Assert.Equal(expected,packet);
    }

    [Fact]
    public void Producer_refuses_unmatched_duplicate_or_invalid_evidence()
    {
        var token=Guid.NewGuid();
        var wire=RelayAttestationTests.Wire(token);
        using var producer=new HmacRelayAttestationProducer(Collector,RandomNumberGenerator.GetBytes(32),new Clock());
        var valid=new DsnRecipient(Recipient,DsnAction.Failed,"5.1.1");
        foreach(var evidence in new RelayOutcomeEvidence[]
        {
            new(Guid.Empty,[valid]),new(Guid.NewGuid(),[valid]),new(token,[]),
            new(token,[valid,valid]),new(token,[valid with {Address="other@example.net"}]),
            new(token,[valid with {Status="5.7.1"}]),new(token,[valid with {Action=DsnAction.Delayed}])
        })
            Assert.Null(producer.Create(evidence,wire));
        Assert.Null(producer.Create(new(token,[valid]),new byte[HmacRelayAttestationVerifier.MaximumWireBytes+1]));
        Assert.Null(producer.Create(new(token,[valid]),new byte[]{1,2,3}));
    }

    [Theory]
    [InlineData(DsnIntakeStatus.Applied,DsnDeliveryResult.Applied)]
    [InlineData(DsnIntakeStatus.Rejected,DsnDeliveryResult.Rejected)]
    [InlineData(DsnIntakeStatus.CorrelationUnavailable,DsnDeliveryResult.Retry)]
    public async Task Client_interoperates_with_real_private_channel(DsnIntakeStatus status,DsnDeliveryResult expected)
    {
        if(!OperatingSystem.IsLinux()) return;
        var dir=Directory.CreateTempSubdirectory("rystem-dsn-client-");
        try
        {
            File.SetUnixFileMode(dir.FullName,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute);
            using var channel=DsnLocalChannel.Bind(dir.FullName);
            using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var processing=channel.AcceptOneAsync((packet,ct)=>
            {
                Assert.Equal(new byte[]{1,2,3},packet.ToArray());
                return Task.FromResult(new DsnIntakeResult(status));
            },deadline.Token);
            var client=new DsnLocalDeliveryClient(dir.FullName);
            Assert.Equal(expected,await client.SendAsync(new byte[]{1,2,3},deadline.Token));
            await processing;
        }
        finally { dir.Delete(recursive:true); }
    }

    [Theory]
    [InlineData("")]
    [InlineData("03")]
    [InlineData("0100")]
    public async Task Missing_unknown_or_extended_ack_is_never_success(string hex)
    {
        if(!OperatingSystem.IsLinux()) return;
        var dir=Directory.CreateTempSubdirectory("rystem-dsn-ack-");
        try
        {
            File.SetUnixFileMode(dir.FullName,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute);
            var path=Path.Combine(dir.FullName,"dsn.sock");
            using var server=new Socket(AddressFamily.Unix,SocketType.Stream,ProtocolType.Unspecified);
            server.Bind(new UnixDomainSocketEndPoint(path));
            File.SetUnixFileMode(path,UnixFileMode.UserRead|UnixFileMode.UserWrite);
            server.Listen(1);
            using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(10));
            async Task Respond()
            {
                using var peer=await server.AcceptAsync(deadline.Token);
                using var stream=new NetworkStream(peer,ownsSocket:false);
                var input=new byte[7];
                await stream.ReadExactlyAsync(input,deadline.Token);
                Assert.Equal(0,await stream.ReadAsync(input.AsMemory(0,1),deadline.Token));
                await stream.WriteAsync(Convert.FromHexString(hex),deadline.Token);
            }
            var response=Respond();
            var client=new DsnLocalDeliveryClient(dir.FullName);
            Assert.Equal(DsnDeliveryResult.Unconfirmed,await client.SendAsync(new byte[]{1,2,3},deadline.Token));
            await response;
        }
        finally { dir.Delete(recursive:true); }
    }
}
