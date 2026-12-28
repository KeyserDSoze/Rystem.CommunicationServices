using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Rystem.CommunicationServices.Client;

/// <summary>Registration in dependency injection.</summary>
public static class RystemEmailServiceCollectionExtensions
{
    /// <summary>Registers one <see cref="IRystemEmailClient"/> and <see cref="IRystemUploadClient"/> over <see cref="IHttpClientFactory"/>. The returned
    /// builder configures its <see cref="HttpClient"/>; a replaced primary handler must not follow redirects. Do not add
    /// a second layer of retries to it.</summary>
    public static IHttpClientBuilder AddRystemEmailClient(this IServiceCollection services, Action<RystemClientOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configure);
        services.AddOptions<RystemClientOptions>().Configure(configure);
        services.TryAddSingleton(sp => new RystemEmailClient(
            sp.GetRequiredService<IHttpClientFactory>().CreateClient(RystemEmailClient.HttpClientName),
            sp.GetRequiredService<IOptions<RystemClientOptions>>().Value));
        services.TryAddSingleton<IRystemEmailClient>(sp => sp.GetRequiredService<RystemEmailClient>());
        services.TryAddSingleton<IRystemUploadClient>(sp => sp.GetRequiredService<RystemEmailClient>());
        // The client lives as long as the application, so connections are renewed by the handler, not by replacing it.
        return services.AddHttpClient(RystemEmailClient.HttpClientName, client => client.Timeout = Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(() => RystemEmailClient.CreateHandler())
            .SetHandlerLifetime(Timeout.InfiniteTimeSpan)
            .RedactLoggedHeaders(_ => true);
    }
}
