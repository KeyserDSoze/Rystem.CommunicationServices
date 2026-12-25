namespace Rystem.CommunicationServices.MailHost.Hosting;

/// <summary>`MailHost --health-probe`: the container health check, which needs no other tool in the image.</summary>
public static class HealthProbe
{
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
