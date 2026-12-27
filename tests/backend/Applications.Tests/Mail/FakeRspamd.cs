using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MimeKit;

namespace Rystem.CommunicationServices.Tests.Mail;

/// <summary>An rspamd stand-in for POST /checkv2. As told, it rejects a message with the GTUBE string in its subject
/// or text, or answers like an engine that cannot.</summary>
public sealed class FakeRspamd : IAsyncDisposable
{
    /// <summary>The standard test string every spam filter rejects.</summary>
    public const string Gtube = "XJS*C4JDBQADN1.NSBN3*2IDNEN*GTUBE-STANDARD-ANTI-UBE-TEST-EMAIL*C.34X";

    /// <remarks>Dropped reads the message and closes the connection. LongReply rejects with more than 1 MiB of
    /// symbols after the action; Unfinished stops in the middle of them and never ends.</remarks>
    public enum Behaviour { Judge, RejectAll, Suspicious, SoftReject, Fail, Garbage, Silent, Dropped, LongReply, Unfinished }

    public sealed record Check(string Path, Dictionary<string, string> Headers, byte[] Message);

    private readonly WebApplication app;

    private FakeRspamd(WebApplication app) => this.app = app;

    public Behaviour Answer { get; set; }
    public ConcurrentQueue<Check> Checks { get; } = new();
    /// <summary>Runs after the message has arrived and before it is answered.</summary>
    public Func<Check, Task>? Meanwhile { get; set; }
    public string Url { get; private set; } = "";

    public static async Task<FakeRspamd> StartAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var fake = new FakeRspamd(builder.Build());
        fake.app.Run(fake.RespondAsync);
        await fake.app.StartAsync();
        fake.Url = fake.app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        return fake;
    }

    private async Task RespondAsync(HttpContext http)
    {
        using var body = new MemoryStream();
        await http.Request.Body.CopyToAsync(body, http.RequestAborted);
        var message = body.ToArray();
        var check = new Check(http.Request.Path,
            http.Request.Headers.ToDictionary(x => x.Key, x => x.Value.ToString(), StringComparer.OrdinalIgnoreCase), message);
        Checks.Enqueue(check);
        if (Meanwhile is { } meanwhile) await meanwhile(check);
        switch (Answer)
        {
            case Behaviour.Fail:
                http.Response.StatusCode = StatusCodes.Status500InternalServerError;
                return;
            case Behaviour.Garbage:
                await http.Response.WriteAsync("<html>not rspamd</html>");
                return;
            case Behaviour.Dropped:
                http.Abort();
                return;
            case Behaviour.LongReply or Behaviour.Unfinished:
                http.Response.ContentType = "application/json";
                await http.Response.WriteAsync(
                    """{"is_skipped":false,"score":1000.0,"required_score":15.0,"action":"reject","symbols":{""");
                await http.Response.WriteAsync("\"LONG\":{\"options\":[\"" + new string('a', 3 * 1024 * 1024));
                await http.Response.Body.FlushAsync();
                if (Answer == Behaviour.LongReply) await http.Response.WriteAsync("\"]}}}");
                else
                {
                    try { await Task.Delay(Timeout.Infinite, http.RequestAborted); }
                    catch (OperationCanceledException) { }
                }
                return;
            case Behaviour.Silent:
                try { await Task.Delay(Timeout.Infinite, http.RequestAborted); }
                catch (OperationCanceledException) { }
                return;
        }
        var action = Answer switch
        {
            Behaviour.RejectAll => "reject",
            Behaviour.Suspicious => "add header",
            Behaviour.SoftReject => "soft reject",
            _ => Marked(message) ? "reject" : "no action"
        };
        http.Response.ContentType = "application/json";
        await http.Response.WriteAsync(JsonSerializer.Serialize(new
        {
            is_skipped = false, score = 1.0, required_score = 15.0, action,
            symbols = new { SECRET_RULE_NAME = new { name = "SECRET_RULE_NAME", score = 1.0 } }
        }));
    }

    private static bool Marked(byte[] message)
    {
        using var parsed = MimeMessage.Load(new MemoryStream(message));
        return (parsed.Subject ?? "").Contains(Gtube, StringComparison.Ordinal) ||
            parsed.From.Mailboxes.Any(x => (x.Name ?? "").Contains(Gtube, StringComparison.Ordinal)) ||
            parsed.BodyParts.OfType<TextPart>().Any(x => x.Text.Contains(Gtube, StringComparison.Ordinal));
    }

    public static string Text(byte[] message)
    {
        using var parsed = MimeMessage.Load(new MemoryStream(message));
        var text = new StringBuilder(parsed.Subject);
        foreach (var part in parsed.BodyParts.OfType<TextPart>()) text.Append('\n').Append(part.Text);
        return text.ToString();
    }

    public ValueTask DisposeAsync() => app.DisposeAsync();
}
