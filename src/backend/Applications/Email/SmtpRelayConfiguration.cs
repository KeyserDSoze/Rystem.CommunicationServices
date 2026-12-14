using System.Globalization;
using Rystem.CommunicationServices.Infrastructures.Email;

namespace Rystem.CommunicationServices.Applications.Email;

public static class SmtpRelayConfiguration
{
    public static SmtpRelayOptions Create(IConfiguration configuration,bool requireAuthentication=false)
    {
        var host=configuration["EmailSmtp:Host"];
        var port=configuration["EmailSmtp:Port"];
        var mode=configuration["EmailSmtp:Tls"];
        if (host is null || !int.TryParse(port,NumberStyles.None,CultureInfo.InvariantCulture,out var number))
            throw new InvalidOperationException("Explicit SMTP relay host, port and TLS mode are required.");
        var tls=mode switch
        {
            "StartTls"=>SmtpRelayTls.StartTls,
            "ImplicitTls"=>SmtpRelayTls.ImplicitTls,
            _=>throw new InvalidOperationException("SMTP relay requires StartTls or ImplicitTls.")
        };
        try
        {
            var options=new SmtpRelayOptions(host,number,tls,configuration["EmailSmtp:Username"],configuration["EmailSmtp:Password"],
                configuration["EmailSmtp:DsnReturnPath"]);
            if(requireAuthentication && options.Username is null)
                throw new InvalidOperationException("Production SMTP dispatch requires explicit relay authentication.");
            return options;
        }
        catch (ArgumentException) { throw new InvalidOperationException("Invalid trusted SMTP relay configuration."); }
    }
}
