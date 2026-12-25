using Rystem.CommunicationServices.MailHost.Inbound;

namespace Rystem.CommunicationServices.MailHost.Hosting;

/// <summary>`MailHost --health-probe`: the container health check, which needs no other tool in the image.</summary>
public static class HealthProbe
{
    /// <summary>The health port of the role this container runs.</summary>
    public static int Port(Func<string, string?> environment)
    {
        var role = environment("MailHost__Role");
        var setting = string.Equals(role, nameof(MailHostRole.Imap), StringComparison.OrdinalIgnoreCase) ? "Imap__HealthPort"
            : string.Equals(role, nameof(MailHostRole.Submission), StringComparison.OrdinalIgnoreCase) ? "Submission__HealthPort"
            : "Mx__HealthPort";
        // The three roles share the default.
        return int.TryParse(environment(setting), out var port) ? port : MxOptions.DefaultHealthPort;
    }

    public static async Task<int> RunAsync(int port)
    {
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        try
        {
            using var response = await client.GetAsync($"http://127.0.0.1:{port}/health/ready");
            return response.IsSuccessStatusCode ? 0 : 1;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException) { return 1; }
    }
}
