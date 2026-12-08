using System.Buffers.Binary;
using System.Net.Sockets;
using Rystem.CommunicationServices.Applications.Email;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Infrastructures.Email;
using Xunit;

namespace Rystem.CommunicationServices.Tests;

public sealed class DsnLocalChannelTests
{
    private static byte[] Frame(byte[] packet)
    {
        var bytes=new byte[4+packet.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes,(uint)packet.Length);
        packet.CopyTo(bytes,4);
        return bytes;
    }

    [Theory]
    [InlineData(DsnIntakeStatus.Applied,DsnLocalReply.Applied)]
    [InlineData(DsnIntakeStatus.Rejected,DsnLocalReply.Rejected)]
    [InlineData(DsnIntakeStatus.CorrelationUnavailable,DsnLocalReply.Retry)]
    [InlineData(DsnIntakeStatus.RecordsDenied,DsnLocalReply.Retry)]
    public async Task Frame_is_applied_once_and_only_confirmed_application_acknowledged(DsnIntakeStatus status,DsnLocalReply reply)
    {
        byte[] payload=[1,2,3,4];
        using var input=new MemoryStream(Frame(payload));
        var calls=0;
        var actual=await DsnLocalChannel.ReadAndApplyAsync(input,(packet,ct)=>
        {
            calls++;
            Assert.Equal(payload,packet.ToArray());
            return Task.FromResult(new DsnIntakeResult(status));
        },CancellationToken.None);
        Assert.Equal(reply,actual);
        Assert.Equal(1,calls);
    }

    [Fact]
    public async Task Invalid_length_truncation_or_trailing_bytes_never_reach_application()
    {
        var oversized=new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(oversized,HmacRelayAttestationVerifier.MaximumPacketBytes+1u);
        var calls=0;
        foreach(var frame in new byte[][] {[],[1,2],[0,0,0,0],oversized,Frame([1,2])[..^1],[..Frame([1,2]),3]})
        {
            using var input=new MemoryStream(frame);
            Assert.Equal(DsnLocalReply.Rejected,await DsnLocalChannel.ReadAndApplyAsync(input,(_,_)=>
            {
                calls++;
                return Task.FromResult(new DsnIntakeResult(DsnIntakeStatus.Applied));
            },CancellationToken.None));
        }
        Assert.Equal(0,calls);
    }

    [Fact]
    public async Task Database_or_application_failure_is_retry_not_acknowledged()
    {
        using var input=new MemoryStream(Frame([1]));
        Assert.Equal(DsnLocalReply.Retry,await DsnLocalChannel.ReadAndApplyAsync(input,(_,_)=>throw new InvalidOperationException(),
            CancellationToken.None));
    }

    [Fact]
    public async Task Private_unix_socket_enforces_directory_permissions_and_single_request()
    {
        if(!OperatingSystem.IsLinux()) return;
        var dir=Directory.CreateTempSubdirectory("rystem-dsn-");
        try
        {
            File.SetUnixFileMode(dir.FullName,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute|UnixFileMode.OtherExecute);
            Assert.Throws<InvalidOperationException>(()=>DsnLocalChannel.Bind(dir.FullName));
            File.SetUnixFileMode(dir.FullName,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute);
            var path=Path.Combine(dir.FullName,DsnLocalChannel.SocketName);
            await File.WriteAllTextAsync(path,"do not overwrite");
            Assert.Throws<InvalidOperationException>(()=>DsnLocalChannel.Bind(dir.FullName));
            Assert.Equal("do not overwrite",await File.ReadAllTextAsync(path));
            File.Delete(path);
            using var channel=DsnLocalChannel.Bind(dir.FullName);
            Assert.Equal(UnixFileMode.UserRead|UnixFileMode.UserWrite,File.GetUnixFileMode(path));
            Assert.Throws<InvalidOperationException>(()=>DsnLocalChannel.Bind(dir.FullName));
            using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var processing=channel.AcceptOneAsync((packet,ct)=>
            {
                Assert.Equal(new byte[]{1,2,3},packet.ToArray());
                return Task.FromResult(new DsnIntakeResult(DsnIntakeStatus.Applied));
            },deadline.Token);
            using var client=new Socket(AddressFamily.Unix,SocketType.Stream,ProtocolType.Unspecified);
            await client.ConnectAsync(new UnixDomainSocketEndPoint(path),deadline.Token);
            using var stream=new NetworkStream(client,ownsSocket:false);
            await stream.WriteAsync(Frame([1,2,3]),deadline.Token);
            client.Shutdown(SocketShutdown.Send);
            var reply=new byte[1];
            await stream.ReadExactlyAsync(reply,deadline.Token);
            Assert.Equal((byte)DsnLocalReply.Applied,reply[0]);
            await processing;
        }
        finally { dir.Delete(recursive:true); }
    }
}
