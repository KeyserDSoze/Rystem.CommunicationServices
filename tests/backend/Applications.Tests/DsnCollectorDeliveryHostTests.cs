using System.Security.Cryptography;
using Rystem.CommunicationServices.Infrastructures.Email;
using Xunit;

namespace Rystem.CommunicationServices.Tests;

public sealed class DsnCollectorDeliveryHostTests
{
    [Fact]
    public async Task Private_configuration_starts_exclusively_and_releases_spool_on_cancellation()
    {
        if(!OperatingSystem.IsLinux()) return;
        var root=Directory.CreateTempSubdirectory("rystem-dsn-host-");
        try
        {
            var spool=root.CreateSubdirectory("spool").FullName;
            var socket=root.CreateSubdirectory("socket").FullName;
            var secrets=root.CreateSubdirectory("keys").FullName;
            var mode=UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute;
            foreach(var dir in new[]{spool,socket,secrets}) File.SetUnixFileMode(dir,mode);
            var keyPath=Path.Combine(secrets,"key");
            var key=RandomNumberGenerator.GetBytes(32);
            await File.WriteAllBytesAsync(keyPath,key);
            File.SetUnixFileMode(keyPath,UnixFileMode.UserRead|UnixFileMode.UserWrite);
            string[] args=["postfix-lab","feedback@lab.test",spool,socket,keyPath,"1"];
            using var stop=new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var run=DsnCollectorDeliveryHost.RunAsync(args,stop.Token);
            try
            {
                Assert.False(run.IsCompleted);
                await Assert.ThrowsAnyAsync<IOException>(()=>DsnCollectorDeliveryHost.RunAsync(args,stop.Token));
            }
            finally
            {
                stop.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>run);
            }
            using var pipeline=new DsnCollectorPipeline("postfix-lab",key,"feedback@lab.test",spool,socket,TimeProvider.System);
            Assert.Equal(DsnSpoolCycleResult.Idle,await pipeline.RunOneAsync(CancellationToken.None));
        }
        finally { root.Delete(recursive:true); }
    }

    [Fact]
    public async Task Invalid_credentials_and_configuration_fail_before_spool_ownership()
    {
        if(!OperatingSystem.IsLinux()) return;
        var root=Directory.CreateTempSubdirectory("rystem-dsn-host-invalid-");
        try
        {
            var spool=root.CreateSubdirectory("spool").FullName;
            var socket=root.CreateSubdirectory("socket").FullName;
            var secrets=root.CreateSubdirectory("keys").FullName;
            var mode=UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute;
            var privateFile=UnixFileMode.UserRead|UnixFileMode.UserWrite;
            foreach(var dir in new[]{spool,socket,secrets}) File.SetUnixFileMode(dir,mode);
            var keyPath=Path.Combine(secrets,"key");
            string[] args=["postfix-lab","feedback@lab.test",spool,socket,keyPath,"1"];
            await Assert.ThrowsAsync<InvalidOperationException>(()=>DsnCollectorDeliveryHost.RunAsync(args,CancellationToken.None));
            await File.WriteAllBytesAsync(keyPath,new byte[33]);
            File.SetUnixFileMode(keyPath,privateFile);
            await Assert.ThrowsAsync<InvalidOperationException>(()=>DsnCollectorDeliveryHost.RunAsync(args,CancellationToken.None));
            await File.WriteAllBytesAsync(keyPath,RandomNumberGenerator.GetBytes(32));
            File.SetUnixFileMode(keyPath,privateFile|UnixFileMode.GroupRead);
            await Assert.ThrowsAsync<InvalidOperationException>(()=>DsnCollectorDeliveryHost.RunAsync(args,CancellationToken.None));
            File.SetUnixFileMode(keyPath,privateFile);
            var link=Path.Combine(secrets,"link");
            File.CreateSymbolicLink(link,keyPath);
            var linked=(string[])args.Clone();
            linked[4]=link;
            await Assert.ThrowsAsync<InvalidOperationException>(()=>DsnCollectorDeliveryHost.RunAsync(linked,CancellationToken.None));
            File.SetUnixFileMode(secrets,mode|UnixFileMode.GroupExecute);
            await Assert.ThrowsAsync<InvalidOperationException>(()=>DsnCollectorDeliveryHost.RunAsync(args,CancellationToken.None));
            File.SetUnixFileMode(secrets,mode);
            var badInterval=(string[])args.Clone();
            badInterval[5]="31";
            await Assert.ThrowsAsync<ArgumentException>(()=>DsnCollectorDeliveryHost.RunAsync(badInterval,CancellationToken.None));
            var relative=(string[])args.Clone();
            relative[4]="key";
            await Assert.ThrowsAsync<ArgumentException>(()=>DsnCollectorDeliveryHost.RunAsync(relative,CancellationToken.None));
            var shared=(string[])args.Clone();
            shared[3]=spool;
            await Assert.ThrowsAsync<ArgumentException>(()=>DsnCollectorDeliveryHost.RunAsync(shared,CancellationToken.None));
            using var cancelled=new CancellationTokenSource();
            cancelled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>DsnCollectorDeliveryHost.RunAsync(args,cancelled.Token));
            Assert.Empty(Directory.GetFileSystemEntries(spool));
        }
        finally { root.Delete(recursive:true); }
    }
}
