using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using Rystem.CommunicationServices.MailHost.Hosting;
using Rystem.CommunicationServices.Tests.Mail;
using Xunit;

namespace Rystem.CommunicationServices.MailHost.Tests.Smtp;

/// <summary>A lab organization in its own schema, and the mx role as a process against it.</summary>
public abstract class MxHostFixture : IAsyncLifetime
{
    protected const string Functions = "rystem_feedback_accepts(text), rystem_feedback_record(uuid,text,text,boolean,integer), " +
        "rystem_feedback_complaint_policy(), rystem_feedback_complaint(uuid,text,uuid,text,text[],text,text)";
    private readonly string schema = "test_" + Guid.NewGuid().ToString("N");
    private readonly string connection = Environment.GetEnvironmentVariable("TEST_POSTGRES")
        ?? "Host=localhost;Port=5432;Database=rystem_test;Username=rystem;Password=rystem_test";
    private string Scoped => new NpgsqlConnectionStringBuilder(connection) { SearchPath = schema }.ConnectionString;

    public Task InitializeAsync() => ExecuteAsync($"CREATE SCHEMA {schema}");

    public async Task DisposeAsync()
    {
        await using (var scoped = new NpgsqlConnection(Scoped)) NpgsqlConnection.ClearPool(scoped);
        await ExecuteAsync($"DROP SCHEMA IF EXISTS {schema} CASCADE");
    }

    private async Task ExecuteAsync(string sql)
    {
        await using var db = new NpgsqlConnection(connection);
        await db.OpenAsync();
        await using var command = new NpgsqlCommand(sql, db);
        await command.ExecuteNonQueryAsync();
    }

    internal Task<DirectLab> LabAsync() => DirectLab.CreateAsync(Scoped, schema);
    internal Task<MailLab> MailLabAsync() => MailLab.CreateAsync(Scoped, schema);
    internal Task<SubmissionLab> SubmissionLabAsync() => SubmissionLab.CreateAsync(Scoped, schema);
    internal Task<SubmissionLab> SubmissionLabAsync(DirectLab direct) =>
        SubmissionLab.CreateAsync(direct.Lab, Scoped, schema, ownsDelivery: false);

    internal static Dictionary<string, string?> Settings(string? database) => new()
    {
        ["MailHost:Role"] = "mx",
        ["Mx:Enabled"] = "true",
        ["Mx:Mode"] = "FeedbackOnly",
        ["Mx:Port"] = "0",
        ["Mx:HealthPort"] = "0",
        ["Mx:ListenAddress"] = "127.0.0.1",
        ["MailPlatform:MxHostName"] = SmtpServer.Name,
        ["ConnectionStrings:PostgresMx"] = database
    };

    internal static WebApplicationFactory<Program> Host(Dictionary<string, string?> settings, string environment = "Testing",
        ILoggerProvider? log = null, Action<IServiceCollection>? services = null) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment(environment);
            foreach (var (key, value) in settings) builder.UseSetting(key, value);
            if (log is not null) builder.ConfigureLogging(x => x.SetMinimumLevel(LogLevel.Trace).AddProvider(log));
            if (services is not null) builder.ConfigureTestServices(services);
        });

    internal static async Task<Wire> ConnectAsync(WebApplicationFactory<Program> host)
    {
        var client = new System.Net.Sockets.TcpClient();
        await client.ConnectAsync(System.Net.IPAddress.Loopback, PortOf(host));
        return new(client);
    }

    internal static int PortOf(WebApplicationFactory<Program> host) =>
        host.Services.GetRequiredService<TcpListenerService>().Endpoint!.Port;
}
