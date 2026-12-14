using Microsoft.AspNetCore.DataProtection;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.RegularExpressions;

namespace Rystem.CommunicationServices.Applications.Administration;

/// <summary>Explicit Linux private key ring and independent certificate. Caller owns certificate lifetime.</summary>
public static class PersistentDataProtection
{
    private const UnixFileMode PrivateDirectory=UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute;
    private const UnixFileMode PrivateFile=UnixFileMode.UserRead|UnixFileMode.UserWrite;

    public static X509Certificate2? Configure(IServiceCollection services,IConfiguration config)
    {
        var mode=config["DataProtection:Mode"];
        if(mode is null or "Default") return null;
        if(mode=="AzureBlobKeyVault")
        {
            AzureDataProtection.Configure(services,config);
            return null;
        }
        if(mode!="FileCertificate" || !OperatingSystem.IsLinux())
            throw new InvalidOperationException("Unsupported persistent data protection mode.");
        return ConfigureLinux(services,config);
    }

    [SupportedOSPlatform("linux")]
    private static X509Certificate2 ConfigureLinux(IServiceCollection services,IConfiguration config)
    {
        X509Certificate2? certificate=null;
        try
        {
            var name=config["DataProtection:ApplicationName"];
            var directory=config["DataProtection:Directory"];
            var path=config["DataProtection:CertificatePath"];
            var password=config["DataProtection:CertificatePassword"];
            if(name is null || !Regex.IsMatch(name,@"\A[a-zA-Z0-9][a-zA-Z0-9._-]{7,79}\z") ||
                string.IsNullOrEmpty(directory)||string.IsNullOrEmpty(path)||string.IsNullOrEmpty(password) ||
                !Path.IsPathFullyQualified(directory)||!Path.IsPathFullyQualified(path))
                throw new InvalidOperationException();
            directory=Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
            path=Path.GetFullPath(path);
            if(path==directory || path.StartsWith(directory+Path.DirectorySeparatorChar,StringComparison.Ordinal))
                throw new InvalidOperationException();
            var ring=new DirectoryInfo(directory);
            var file=new FileInfo(path);
            if(!ring.Exists || !file.Exists || file.Length is <=0 or >1048576 ||
                File.GetUnixFileMode(directory)!=PrivateDirectory || File.GetUnixFileMode(path)!=PrivateFile ||
                file.LinkTarget is not null)
                throw new InvalidOperationException();
            CheckAncestors(ring);
            CheckAncestors(file.Directory ?? throw new InvalidOperationException());
            // Only a private, independently reviewed key ring. Reject symlinks,
            // subdirectories and unrecognized file types, not just the root.
            foreach(var entry in ring.EnumerateFileSystemInfos())
            {
                if(entry is not FileInfo item || item.LinkTarget is not null ||
                    item.Length is <=0 or >1048576 ||
                    (File.GetUnixFileMode(item.FullName)&(UnixFileMode.GroupWrite|UnixFileMode.OtherWrite))!=0 ||
                    !Regex.IsMatch(item.Name,@"\A(?:key|revocation)-[a-zA-Z0-9-]+\.xml\z"))
                    throw new InvalidOperationException();
            }
            certificate=X509CertificateLoader.LoadPkcs12FromFile(path,password,X509KeyStorageFlags.EphemeralKeySet);
            using var rsa=certificate.GetRSAPrivateKey();
            var now=DateTime.UtcNow;
            if(rsa is null || rsa.KeySize<2048 || certificate.NotBefore.ToUniversalTime()>now ||
                certificate.NotAfter.ToUniversalTime()<=now.AddDays(7))
                throw new InvalidOperationException();
            services.AddDataProtection().SetApplicationName(name).PersistKeysToFileSystem(ring)
                .ProtectKeysWithCertificate(certificate).UnprotectKeysWithAnyCertificate(certificate);
            return certificate;
        }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or ArgumentException or
            InvalidOperationException or CryptographicException or NotSupportedException)
        {
            certificate?.Dispose();
            throw new InvalidOperationException("Invalid private data protection key-ring configuration.");
        }
    }

    private static void CheckAncestors(DirectoryInfo directory)
    {
        for(DirectoryInfo? current=directory;current is not null;current=current.Parent)
            if(!current.Exists || current.LinkTarget is not null)
                throw new InvalidOperationException();
    }
}
