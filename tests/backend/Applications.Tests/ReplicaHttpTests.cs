using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Rystem.CommunicationServices.Tests;

/// <summary>Several copies of the web application behind one load balancer, and one of them being removed.</summary>
public sealed class ReplicaHttpTests : PostgresHostFixture
{
    [Fact]
    public async Task A_session_started_on_one_replica_continues_on_another_with_a_shared_key_ring()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var ring = new KeyRing();
        await using var first = MakeFactory(Initial).WithWebHostBuilder(ring.Use);
        await using var second = MakeFactory(Initial).WithWebHostBuilder(ring.Use);
        using var one = Browser(first);
        using var two = Browser(second);
        var cookies = new Dictionary<string, string>();

        var csrf = (await SendAsync(one, cookies, HttpMethod.Get, "/api/admin/auth/csrf")).Body.GetProperty("token").GetString();
        var login = await SendAsync(two, cookies, HttpMethod.Post, "/api/admin/auth/login", csrf,
            new { username = "admin", password = Initial });
        Assert.Equal(HttpStatusCode.OK, login.Status);
        var me = await SendAsync(one, cookies, HttpMethod.Get, "/api/admin/auth/me");

        Assert.Equal(HttpStatusCode.OK, me.Status);
    }

    [Fact]
    public async Task Kubernetes_production_refuses_a_key_ring_of_its_own()
    {
        await using var host = MakeFactory(null).WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Production");
            builder.UseSetting("KUBERNETES_SERVICE_HOST", "10.0.0.1");
        });

        var error = Assert.ThrowsAny<Exception>(() => host.CreateClient());

        Assert.Contains("shared Data Protection key ring", error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_replica_that_is_stopping_reports_not_ready_and_stays_alive()
    {
        var stopping = new HeldShutdown();
        await using var host = MakeFactory(Initial).WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services => services.AddSingleton<IHostedService>(stopping)));
        using var client = host.CreateClient();
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/ready")).StatusCode);

        host.Services.GetRequiredService<IHostApplicationLifetime>().StopApplication();
        await stopping.Reached.Task.WaitAsync(TimeSpan.FromSeconds(30));
        try
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, (await client.GetAsync("/api/ready")).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/health")).StatusCode);
        }
        finally { stopping.Release.SetResult(); }
    }

    private static HttpClient Browser(WebApplicationFactory<Program> host) => host.CreateClient(new WebApplicationFactoryClientOptions
    {
        BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false, HandleCookies = false
    });

    // One cookie jar for both replicas, as a browser behind a load balancer has.
    private static async Task<(HttpStatusCode Status, JsonElement Body)> SendAsync(HttpClient client,
        Dictionary<string, string> cookies, HttpMethod method, string path, string? csrf = null, object? body = null)
    {
        using var request = new HttpRequestMessage(method, path);
        if (body is not null) request.Content = JsonContent.Create(body);
        if (csrf is not null) request.Headers.Add("X-CSRF-TOKEN", csrf);
        if (cookies.Count > 0) request.Headers.Add("Cookie", string.Join("; ", cookies.Select(x => x.Key + "=" + x.Value)));
        using var response = await client.SendAsync(request);
        if (response.Headers.TryGetValues("Set-Cookie", out var set))
            foreach (var cookie in set)
            {
                var pair = cookie.Split(';')[0];
                cookies[pair[..pair.IndexOf('=')]] = pair[(pair.IndexOf('=') + 1)..];
            }
        var text = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone());
    }

    private sealed class HeldShutdown : IHostedLifecycleService
    {
        public TaskCompletionSource Reached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task StoppingAsync(CancellationToken cancellationToken)
        {
            Reached.TrySetResult();
            await Release.Task.WaitAsync(cancellationToken);
        }
        public Task StartingAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class KeyRing : IDisposable
    {
        private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("rystem-replica-dp-");

        public KeyRing()
        {
            if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
            var ring = Directory.CreateDirectory(Path.Combine(root.FullName, "ring"),
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            using var rsa = RSA.Create(2048);
            var request = new CertificateRequest("CN=synthetic-dp", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            using var generated = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
            var path = Path.Combine(root.FullName, "wrapping.pfx");
            File.WriteAllBytes(path, generated.Export(X509ContentType.Pfx, "synthetic-pass"));
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            Settings = new()
            {
                ["DataProtection:Mode"] = "FileCertificate", ["DataProtection:ApplicationName"] = "rystem-synthetic",
                ["DataProtection:Directory"] = ring.FullName, ["DataProtection:CertificatePath"] = path,
                ["DataProtection:CertificatePassword"] = "synthetic-pass"
            };
        }

        private Dictionary<string, string?> Settings { get; }

        public void Use(IWebHostBuilder builder)
        {
            foreach (var (key, value) in Settings) builder.UseSetting(key, value);
        }

        public void Dispose() => root.Delete(true);
    }
}
