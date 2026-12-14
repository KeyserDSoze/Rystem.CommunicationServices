using Rystem.CommunicationServices.Business.Storage;
using Rystem.CommunicationServices.Infrastructures.Storage;
using Xunit;

namespace Rystem.CommunicationServices.Tests;

public sealed class LocalArtifactStoreTests
{
    [Fact]
    public async Task Immutable_retry_tenant_separation_and_integrity()
    {
        if(!OperatingSystem.IsLinux()) return;
        var root=Directory.CreateTempSubdirectory("rystem-artifacts-");
        try
        {
            File.SetUnixFileMode(root.FullName,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute);
            IArtifactStore store=new LocalArtifactStore(root.FullName);
            var key=new ArtifactKey(Guid.NewGuid(),Guid.NewGuid());
            byte[] content=[1,2,3,4];
            var first=await store.PutAsync(key,content,CancellationToken.None);
            Assert.True(first.Stored);
            Assert.False((await store.PutAsync(key,content,CancellationToken.None)).Stored);
            Assert.Equal(content,await store.ReadAsync(first.Reference,CancellationToken.None));
            await Assert.ThrowsAsync<InvalidOperationException>(()=>store.PutAsync(key,new byte[]{4,3,2,1},CancellationToken.None));
            var other=key with {TenantId=Guid.NewGuid()};
            Assert.True((await store.PutAsync(other,content,CancellationToken.None)).Stored);
            await Assert.ThrowsAsync<ArgumentException>(()=>store.PutAsync(default,content,CancellationToken.None));
            await Assert.ThrowsAsync<ArgumentException>(()=>store.PutAsync(key,ReadOnlyMemory<byte>.Empty,CancellationToken.None));
            var file=Path.Combine(root.FullName,key.TenantId.ToString("N"),key.ObjectId.ToString("N")+".artifact");
            Assert.Equal(UnixFileMode.UserRead|UnixFileMode.UserWrite,File.GetUnixFileMode(file));
            File.WriteAllBytes(file,[4,3,2,1]);
            await Assert.ThrowsAsync<InvalidOperationException>(()=>store.ReadAsync(first.Reference,CancellationToken.None));
            File.WriteAllBytes(file,content);
            File.SetUnixFileMode(file,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.GroupRead);
            await Assert.ThrowsAsync<InvalidOperationException>(()=>store.ReadAsync(first.Reference,CancellationToken.None));
            Assert.DoesNotContain(key.TenantId.ToString(),first.ToString());
        }
        finally { root.Delete(recursive:true); }
    }
}
