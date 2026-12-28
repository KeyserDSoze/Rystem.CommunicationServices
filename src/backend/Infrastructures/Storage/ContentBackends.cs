using System.Runtime.InteropServices;
using Azure;
using Azure.Identity;
using Azure.Storage;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Rystem.CommunicationServices.Business.Mail;

namespace Rystem.CommunicationServices.Infrastructures.Storage;

/// <summary>Where the ciphertext lives. Names are content/v1/{tenant}/{content}.</summary>
public interface IContentObjectBackend
{
    /// <summary>Create-only and durable when it returns; nothing readable is left when reading the source fails.</summary>
    Task PutAsync(string name, Stream ciphertext, CancellationToken ct);
    /// <returns>Null when there is no such object.</returns>
    Task<Stream?> OpenAsync(string name, long offset, CancellationToken ct);
    Task DeleteAsync(string name, CancellationToken ct);
    /// <summary>Removes unfinished writes not touched for this long, where the store does not do it itself.</summary>
    Task RemoveLeftoversAsync(TimeSpan olderThan, CancellationToken ct) => Task.CompletedTask;
}

/// <summary>A private folder, shared by every process that reads or writes mail (same volume). For development and
/// single-server installations.</summary>
public sealed class LocalContentBackend : IContentObjectBackend
{
    private const UnixFileMode Folder = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    private readonly string root;

    public LocalContentBackend(string root)
    {
        if (string.IsNullOrWhiteSpace(root) || !Path.IsPathFullyQualified(root))
            throw new ArgumentException("The content folder is an absolute path.");
        this.root = root;
    }

    public async Task PutAsync(string name, Stream ciphertext, CancellationToken ct)
    {
        var path = Path.Combine(root, name);
        var directory = Path.GetDirectoryName(path)!;
        var temporary = path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            CreateFolders(directory);
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            await using (var file = new FileStream(temporary, options))
            {
                await ciphertext.CopyToAsync(file, ct);
                file.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: false);
            Sync(directory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new ContentUnavailableException();
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    public Task<Stream?> OpenAsync(string name, long offset, CancellationToken ct)
    {
        var path = Path.Combine(root, name);
        try
        {
            var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.Asynchronous);
            file.Position = Math.Min(offset, file.Length);
            return Task.FromResult<Stream?>(file);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return Task.FromResult<Stream?>(null); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { throw new ContentUnavailableException(); }
    }

    public Task DeleteAsync(string name, CancellationToken ct)
    {
        try { File.Delete(Path.Combine(root, name)); }
        catch (DirectoryNotFoundException) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { throw new ContentUnavailableException(); }
        return Task.CompletedTask;
    }

    // A process killed while writing leaves its temporary file, which no record names.
    public Task RemoveLeftoversAsync(TimeSpan olderThan, CancellationToken ct)
    {
        var before = DateTime.UtcNow - olderThan;
        try
        {
            foreach (var path in Directory.EnumerateFiles(root, "*.tmp-*", SearchOption.AllDirectories))
            {
                ct.ThrowIfCancellationRequested();
                if (File.GetLastWriteTimeUtc(path) < before) File.Delete(path);
            }
        }
        catch (DirectoryNotFoundException) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { throw new ContentUnavailableException(); }
        return Task.CompletedTask;
    }

    private void CreateFolders(string directory)
    {
        if (Directory.Exists(directory)) return;
        var parent = Path.GetDirectoryName(directory)!;
        CreateFolders(parent);
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(directory);
        else Directory.CreateDirectory(directory, Folder);
        Sync(parent);
    }

    // A renamed or new file is durable only once its folder is flushed; .NET has no call for that.
    private static void Sync(string directory)
    {
        if (OperatingSystem.IsWindows()) return;
        var descriptor = Open(directory, 0);
        if (descriptor < 0) throw new IOException("The content folder cannot be opened.");
        try
        {
            if (FileSync(descriptor) != 0) throw new IOException("The content folder cannot be flushed.");
        }
        finally { Close(descriptor); }
    }

    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    private static extern int Open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);
    [DllImport("libc", EntryPoint = "fsync", SetLastError = true)]
    private static extern int FileSync(int descriptor);
    [DllImport("libc", EntryPoint = "close")]
    private static extern int Close(int descriptor);
}

public sealed class AzureBlobContentBackend : IContentObjectBackend
{
    private const int BlockBytes = 4 * 1024 * 1024;
    private readonly BlobContainerClient container;

    public AzureBlobContentBackend(BlobContainerClient container)
    {
        ArgumentNullException.ThrowIfNull(container);
        if (container.Uri.Scheme != Uri.UriSchemeHttps) throw new ArgumentException("Blob storage needs HTTPS.");
        this.container = container;
    }

    public async Task PutAsync(string name, Stream ciphertext, CancellationToken ct)
    {
        try
        {
            await container.GetBlobClient(name).UploadAsync(ciphertext, new BlobUploadOptions
            {
                Conditions = new() { IfNoneMatch = ETag.All },
                HttpHeaders = new() { ContentType = "application/octet-stream" },
                TransferOptions = new StorageTransferOptions
                    { MaximumConcurrency = 1, InitialTransferSize = BlockBytes, MaximumTransferSize = BlockBytes }
            }, ct);
        }
        catch (Exception ex) when (Unavailable(ex, ct)) { throw new ContentUnavailableException(); }
    }

    public async Task<Stream?> OpenAsync(string name, long offset, CancellationToken ct)
    {
        try
        {
            var response = await container.GetBlobClient(name).DownloadStreamingAsync(
                new BlobDownloadOptions { Range = new HttpRange(offset) }, ct);
            return response.Value.Content;
        }
        catch (RequestFailedException ex) when (ex.Status == 404) { return null; }
        catch (Exception ex) when (Unavailable(ex, ct)) { throw new ContentUnavailableException(); }
    }

    public async Task DeleteAsync(string name, CancellationToken ct)
    {
        try { await container.GetBlobClient(name).DeleteIfExistsAsync(cancellationToken: ct); }
        catch (Exception ex) when (Unavailable(ex, ct)) { throw new ContentUnavailableException(); }
    }

    // Also what the SDK throws besides a refusal: several failures as one after its retries, a token that cannot be had,
    // the network, and its own time-outs.
    internal static bool Unavailable(Exception ex, CancellationToken ct) =>
        ex is RequestFailedException or AggregateException or AuthenticationFailedException or HttpRequestException
            or IOException || ex is OperationCanceledException && !ct.IsCancellationRequested;
}
