using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Options;

namespace Rystem.CommunicationServices.Client;

/// <summary>Registration in dependency injection.</summary>
public static class RystemEmailServiceCollectionExtensions
{
    private const string ResilienceHandler = "Microsoft.Extensions.Http.Resilience.ResilienceHandler";

    /// <summary>Registers one <see cref="IRystemEmailClient"/> and <see cref="IRystemUploadClient"/> over <see cref="IHttpClientFactory"/>. The returned
    /// builder configures its <see cref="HttpClient"/>; automatic redirects are turned off on a replaced primary
    /// handler too. The client
    /// retries by itself: the handlers of <c>Microsoft.Extensions.Http.Resilience</c>, also those added to every client
    /// of the application, are removed from it. Do not add another layer of retries.</summary>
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
        // After every other configuration. The client must see each attempt to say whether a message may have been
        // accepted, and a second layer of retries would multiply its attempts.
        services.PostConfigure<HttpClientFactoryOptions>(RystemEmailClient.HttpClientName, factory =>
            factory.HttpMessageHandlerBuilderActions.Add(builder =>
            {
                foreach (var added in builder.AdditionalHandlers.Where(x => x.GetType().FullName == ResilienceHandler).ToArray())
                    builder.AdditionalHandlers.Remove(added);
                RystemEmailClient.FollowNoRedirect(builder.PrimaryHandler);
            }));
        // The client lives as long as the application, so connections are renewed by the handler, not by replacing it.
        return services.AddHttpClient(RystemEmailClient.HttpClientName, client => client.Timeout = Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(() => RystemEmailClient.CreateHandler())
            .SetHandlerLifetime(Timeout.InfiniteTimeSpan)
            .RedactLoggedHeaders(_ => true);
    }
}
