using Azure.Security.KeyVault.Secrets;
using Rystem.CommunicationServices.Infrastructures.Cloud;
using System.Text.RegularExpressions;

namespace Rystem.CommunicationServices.Applications.Security;

/// <summary>Explicit startup snapshot; never enumerate vault secrets or import arbitrary configuration.</summary>
public static class VersionedKeyVaultSecrets
{
    private static readonly IReadOnlyDictionary<string,string> Slots=new Dictionary<string,string>(StringComparer.Ordinal)
    {
        ["DkimWrappingKey"]="EmailDkim:WrappingKeyBase64",
        ["DnsCredentialWrappingKey"]="EmailDns:Provisioning:WrappingKeyBase64",
        ["SmtpPassword"]="EmailSmtp:Password",
        ["DataProtectionCertificatePassword"]="DataProtection:CertificatePassword"
    };

    public sealed record Reference(string Slot,string Name,string Version)
    {
        public override string ToString()=>"Secret reference [redacted]";
    }

    public sealed record Settings(Uri Vault,Guid ClientId,IReadOnlyList<Reference> References)
    {
        public override string ToString()=>"Key Vault settings [redacted]";
    }

    public static Settings? Parse(IConfiguration config)
    {
        var mode=config["KeyVaultSecrets:Mode"];
        if(mode is null or "Disabled") return null;
        if(mode!="VersionPinned")
            throw new InvalidOperationException("Unsupported Key Vault secret configuration.");
        var name=config["KeyVaultSecrets:VaultName"];
        if(name is null || !Regex.IsMatch(name,@"\A[a-z][a-z0-9-]{1,22}[a-z0-9]\z") || name.Contains("--",StringComparison.Ordinal) ||
            !Guid.TryParseExact(config["KeyVaultSecrets:ManagedIdentityClientId"],"D",out var id) || id==Guid.Empty)
            throw new InvalidOperationException("Explicit Key Vault name and identity required.");
        var references=new List<Reference>();
        var used=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach(var entry in config.GetSection("KeyVaultSecrets:References").GetChildren())
        {
            var secret=entry["Name"];
            var version=entry["Version"];
            if(!Slots.TryGetValue(entry.Key,out var target) || config[target] is not null ||
                entry.Value is not null || entry.GetChildren().Any(x=>x.Key is not ("Name" or "Version")) ||
                secret is null || !Regex.IsMatch(secret,@"\A[A-Za-z0-9-]{1,127}\z") ||
                version is null || !Regex.IsMatch(version,@"\A[0-9a-f]{32}\z") ||
                !used.Add(secret))
                throw new InvalidOperationException("Invalid or conflicting versioned secret reference.");
            references.Add(new(entry.Key,secret,version));
        }
        if(references.Count==0)
            throw new InvalidOperationException("At least one explicit secret reference is required.");
        return new(new Uri($"https://{name}.vault.azure.net"),id,references.AsReadOnly());
    }

    public static async Task<IReadOnlyDictionary<string,string?>> ReadAllAsync(Settings settings,
        Func<Reference,CancellationToken,Task<string>> read,CancellationToken ct)
    {
        var result=new Dictionary<string,string?>(StringComparer.Ordinal);
        try
        {
            foreach(var reference in settings.References)
            {
                ct.ThrowIfCancellationRequested();
                if(!Slots.TryGetValue(reference.Slot,out var target) || result.ContainsKey(target))
                    throw new InvalidOperationException();
                var value=await read(reference,ct);
                if(string.IsNullOrWhiteSpace(value)||value.Length>4096)
                    throw new InvalidOperationException();
                result.Add(target,value);
            }
            return result;
        }
        catch(OperationCanceledException) when(ct.IsCancellationRequested) { throw; }
        catch(Exception)
        {
            throw new InvalidOperationException("Versioned Key Vault secret acquisition failed.");
        }
    }

    public static async Task ApplyAsync(ConfigurationManager config,CancellationToken ct)
    {
        var settings=Parse(config);
        if(settings is null) return;
        var options=new SecretClientOptions();
        options.Diagnostics.IsLoggingEnabled=false;
        options.Diagnostics.IsLoggingContentEnabled=false;
        options.Diagnostics.IsDistributedTracingEnabled=false;
        options.Retry.MaxRetries=1;
        options.Retry.NetworkTimeout=TimeSpan.FromSeconds(10);
        var credential=AzureIdentity.Read(config).Credential(settings.ClientId.ToString("D"));
        var client=new SecretClient(settings.Vault,credential,options);
        var values=await ReadAllAsync(settings,async(reference,token)=>
        {
            var response=await client.GetSecretAsync(reference.Name,reference.Version,cancellationToken:token);
            var secret=response.Value;
            var now=DateTimeOffset.UtcNow;
            if(!string.Equals(secret.Name,reference.Name,StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(secret.Properties.Version,reference.Version,StringComparison.Ordinal) ||
                secret.Properties.Enabled!=true ||
                secret.Properties.NotBefore is { } notBefore && notBefore>now ||
                secret.Properties.ExpiresOn is not { } expires || expires<=now)
                throw new InvalidOperationException();
            return secret.Value;
        },ct);
        // All reads succeed before adding any values. The snapshot is process
        // memory only, and intentionally does not reload or follow latest.
        config.AddInMemoryCollection(values);
    }
}
