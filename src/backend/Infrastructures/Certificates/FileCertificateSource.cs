using System.Net.Security;
using System.Security.Cryptography;
using System.Text;
using Rystem.CommunicationServices.Business.Mail.Certificates;

namespace Rystem.CommunicationServices.Infrastructures.Certificates;

/// <param name="DefaultFor">Usages for which this host answers a client that names no host or an unknown one.</param>
public sealed record CertificateHost(string HostName, IReadOnlyList<CertificateUsage> Usages,
    IReadOnlyList<CertificateUsage> DefaultFor, string CertificatePath, string KeyPath, string? KeyPasswordPath = null);

/// <param name="Error">Why the files on disk are not the ones being served.</param>
public sealed record CertificateState(string HostName, string? Generation, DateTimeOffset? NotAfter, string? Error);

/// <summary>Certificates from operator files (006-US-02). A replacement that does not pass the checks is not used: the
/// last good certificate stays (006-FR-003), and there is never a fallback to another one.</summary>
public sealed class FileCertificateSource : ICertificateSource
{
    private const int MaximumBytes = 64 * 1024;
    private readonly IReadOnlyList<CertificateHost> hosts;
    private readonly TimeProvider time;
    private readonly object gate = new();
    private volatile ServerCertificate?[] loaded;
    private volatile CertificateState[] states;

    public FileCertificateSource(IReadOnlyList<CertificateHost> hosts, TimeProvider time)
    {
        this.hosts = hosts;
        this.time = time;
        loaded = new ServerCertificate?[hosts.Count];
        states = hosts.Select(x => new CertificateState(x.HostName, null, null, null)).ToArray();
        Refresh();
    }

    public IReadOnlyList<CertificateState> States => states;

    public void Refresh()
    {
        lock (gate)
        {
            var current = loaded.ToArray();
            var next = new CertificateState[hosts.Count];
            for (var i = 0; i < hosts.Count; i++)
            {
                var error = Load(hosts[i], ref current[i]);
                next[i] = new(hosts[i].HostName, current[i]?.Generation, current[i]?.NotAfter, error);
            }
            // Contexts in use by a handshake are left to the garbage collector.
            loaded = current;
            states = next;
        }
    }

    public ServerCertificate? Select(CertificateUsage usage, string? serverName)
    {
        var current = loaded;
        ServerCertificate? fallback = null;
        for (var i = 0; i < hosts.Count; i++)
        {
            if (!hosts[i].Usages.Contains(usage) || current[i] is not { } certificate) continue;
            if (string.Equals(hosts[i].HostName, serverName, StringComparison.OrdinalIgnoreCase)) return certificate;
            if (hosts[i].DefaultFor.Contains(usage)) fallback = certificate;
        }
        return fallback;
    }

    private string? Load(CertificateHost host, ref ServerCertificate? certificate)
    {
        string chain, key;
        string? password;
        try
        {
            chain = Read(host.CertificatePath);
            key = Read(host.KeyPath);
            password = host.KeyPasswordPath is null ? null : Read(host.KeyPasswordPath).TrimEnd('\r', '\n');
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return "unreadable"; }
        var generation = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(chain + "\0" + key + "\0" + password)))[..16];
        if (certificate?.Generation == generation) return null;
        var check = CertificateValidator.Load(chain, key, password, host.HostName, time.GetUtcNow());
        if (check.Error is not null) return check.Error;
        certificate = new(host.HostName,
            SslStreamCertificateContext.Create(check.Leaf!, check.Intermediates, offline: true), generation,
            check.Leaf!.NotBefore.ToUniversalTime(), check.Leaf.NotAfter.ToUniversalTime());
        return null;
    }

    // A link, as Kubernetes mounts secrets, is followed only while it stays in the folder of the configured path.
    private static string Read(string path)
    {
        var full = Path.GetFullPath(path);
        var target = new FileInfo(full).ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? full;
        var mount = Path.GetDirectoryName(full)! + Path.DirectorySeparatorChar;
        if (!target.StartsWith(mount, StringComparison.Ordinal)) throw new IOException("Outside the mounted folder.");
        using var stream = File.OpenRead(target);
        if (stream.Length > MaximumBytes) throw new IOException("Too large.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
