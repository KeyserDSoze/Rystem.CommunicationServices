using Rystem.CommunicationServices.Applications.Administration;

namespace Rystem.CommunicationServices.MailHost.Hosting;

/// <summary>Open connections of a listener on its health port: CPU says little about clients that mostly wait.</summary>
public static class ListenerMetrics
{
    public static void MapConnectionMetrics(this WebApplication app, Func<IServiceProvider, (int Open, int Maximum)> read)
    {
        if (!app.Configuration.GetValue<bool>(ScalingMetrics.Setting)) return;
        app.MapScalingMetrics(_ =>
        {
            var (open, maximum) = read(app.Services);
            return Task.FromResult<(string, long)[]>(
                [("rystem_connections_open", open), ("rystem_connections_maximum", maximum)]);
        });
    }
}
