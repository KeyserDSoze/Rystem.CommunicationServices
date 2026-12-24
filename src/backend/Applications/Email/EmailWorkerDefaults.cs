namespace Rystem.CommunicationServices.Applications.Email;

/// <summary>Without retention and proof refresh sending stops by itself, so a combined host serving the
/// public API runs both unless told otherwise. Split profiles keep their explicit flags.</summary>
public static class EmailWorkerDefaults
{
    public const string Retention="EmailOutbox:RetentionEnabled";
    public const string DnsRefresh="EmailDns:RefreshEnabled";

    public static bool Enabled(IConfiguration configuration,string flag) =>
        configuration.GetValue<bool?>(flag) ?? OnByDefault(configuration);

    public static bool OnByDefault(IConfiguration configuration) =>
        configuration["HostRuntime:Profile"] is null or "Combined" &&
        configuration.GetValue<bool>("EmailPublicApi:Enabled");

    public static void RequireConnection(IConfiguration configuration,string name,string flag)
    {
        if(string.IsNullOrWhiteSpace(configuration.GetConnectionString(name)))
            throw new InvalidOperationException($"Missing ConnectionStrings:{name}. Set it, or disable the worker with {flag}=false.");
    }
}
