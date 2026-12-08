using System.Text.Json.Serialization;
using Rystem.CommunicationServices.Domains.Email;

namespace Rystem.CommunicationServices.Infrastructures.Email;

public enum SmtpRelayTls { StartTls=1, ImplicitTls=2 }

// Trusted deployment configuration only. No caller-supplied destination or TLS bypass.
public sealed class SmtpRelayOptions
{
    public SmtpRelayOptions(string host,int port,SmtpRelayTls tls,string? username=null,string? password=null,string? dsnReturnPath=null)
    {
        if(string.IsNullOrWhiteSpace(host) || host.Length>253 ||
            host.Any(c=>!char.IsAscii(c) || char.IsWhiteSpace(c) || char.IsControl(c)) ||
            Uri.CheckHostName(host)==UriHostNameType.Unknown || port is <1 or >65535 ||
            !Enum.IsDefined(tls) || (username is null)!=(password is null) ||
            username is not null && (string.IsNullOrWhiteSpace(username) || username.Length>256 || username.Any(char.IsControl)) ||
            password is not null && (password.Length is 0 or >1024 || password.Any(char.IsControl)))
            throw new ArgumentException("Invalid trusted SMTP relay configuration.");
        if(dsnReturnPath is not null && (SenderAddress.Normalize(dsnReturnPath) is not { } normalized ||
            !string.Equals(normalized,dsnReturnPath,StringComparison.Ordinal)))
            throw new ArgumentException("Invalid trusted SMTP DSN return path.");
        DsnReturnPath=dsnReturnPath;
        Host=host;
        Port=port;
        Tls=tls;
        Username=username;
        Password=password;
    }

    [JsonIgnore] public string Host {get;}
    public int Port {get;}
    public SmtpRelayTls Tls {get;}
    [JsonIgnore] public string? Username {get;}
    [JsonIgnore] public string? Password {get;}
    [JsonIgnore] public string? DsnReturnPath {get;}
    public override string ToString() => "SmtpRelayOptions [redacted]";
}
