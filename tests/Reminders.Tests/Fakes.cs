using System.Net;
using System.Text;
using Reminders.Core;
using Reminders.Core.Sources;

namespace Reminders.Tests;

/// <summary>Answers HTTP requests in memory, so no test ever talks to Apple, Google or Canvas.</summary>
internal sealed class FakeHttp : HttpMessageHandler
{
    public readonly List<(string Method, string Url, string Body, Dictionary<string, string> Headers)> Requests = new();
    public Func<HttpRequestMessage, string, HttpResponseMessage> Handle { get; set; } = (_, _) => new HttpResponseMessage(HttpStatusCode.NotFound);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        string body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
        var headers = request.Headers.ToDictionary(h => h.Key, h => string.Join(",", h.Value), StringComparer.OrdinalIgnoreCase);
        Requests.Add((request.Method.Method, request.RequestUri!.ToString(), body, headers));
        var response = Handle(request, body);
        response.RequestMessage ??= request;
        return response;
    }

    public static HttpResponseMessage Text(HttpStatusCode code, string text, string type = "application/xml")
        => new(code) { Content = new StringContent(text, Encoding.UTF8, type) };

    public static HttpResponseMessage Json(string json, HttpStatusCode code = HttpStatusCode.OK)
        => new(code) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
}

/// <summary>A throwaway settings folder plus a context wired to <see cref="FakeHttp"/>.</summary>
internal sealed class TestEnv : IDisposable
{
    public readonly string Dir = Path.Combine(Path.GetTempPath(), "reminders-test-" + Guid.NewGuid().ToString("N"));
    public readonly FakeHttp Http = new();
    public readonly Store Store;
    public readonly SourceContext Ctx;
    public DateTime Now = new(2026, 11, 16, 10, 0, 0); // a Monday

    public TestEnv()
    {
        Store = new Store(Dir);
        Ctx = new SourceContext
        {
            Store = Store, Settings = new Settings(), Secrets = new Secrets(), Http = new HttpClient(Http), Now = () => Now,
        };
        ICloudSource.ForgetHome();
    }

    public void Dispose()
    {
        try { Directory.Delete(Dir, recursive: true); } catch (IOException) { }
    }
}
