using System.Net;
using System.Text;
using System.Text.Json.Nodes;

namespace Rystem.CommunicationServices.Tests;

public sealed record SeenRequest(string Method, Uri Uri, string Authorization, string Body);

/// <summary>A provider API in memory: what was asked of it, and how it can be made to misbehave.</summary>
public abstract class FakeProviderHttp : HttpMessageHandler
{
    protected ZoneFault? Fault { get; private set; }
    public List<SeenRequest> Requests { get; } = [];
    public Func<SeenRequest, Task<HttpResponseMessage?>>? Intercept;

    public void Fail(ZoneFault fault) => Fault = fault;

    protected abstract HttpResponseMessage Answer(SeenRequest request);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var seen = new SeenRequest(request.Method.Method, request.RequestUri!,
            request.Headers.TryGetValues("Authorization", out var values) ? string.Join(",", values) : "",
            request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct));
        lock (Requests) Requests.Add(seen);
        if (Intercept is not null && await Intercept(seen).WaitAsync(ct) is { } intercepted) return intercepted;
        return Answer(seen);
    }

    public static HttpResponseMessage Json(HttpStatusCode status, JsonNode body) => new(status)
        { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };

    public static HttpResponseMessage Xml(HttpStatusCode status, string body) => new(status)
        { Content = new StringContent(body, Encoding.UTF8, "text/xml") };

    public static string Fixture(string provider, string name) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Dns", provider, name));

    protected static Dictionary<string, string> Query(Uri uri) => uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
        .Select(x => x.Split('=', 2)).ToDictionary(x => Uri.UnescapeDataString(x[0]), x => x.Length == 2 ? Uri.UnescapeDataString(x[1]) : "");

    /// <summary>Zone-file text: character-strings of at most 255, each quoted. Test data is ASCII.</summary>
    protected static string Quote(string value) => string.Join(' ', value.Chunk(255)
        .Select(x => "\"" + new string(x).Replace("\\", "\\\\").Replace("\"", "\\\"") + "\""));

    protected static string Unquote(string content)
    {
        if (!content.StartsWith('"')) return content;
        var text = new StringBuilder();
        var quoted = false;
        for (var i = 0; i < content.Length; i++)
        {
            if (content[i] == '"') quoted = !quoted;
            else if (content[i] == '\\') text.Append(content[++i]);
            else if (quoted) text.Append(content[i]);
        }
        return text.ToString();
    }

    // The provider under test does not own the transport.
    protected override void Dispose(bool disposing) { }
}
