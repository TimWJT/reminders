using System.Net;

namespace Reminders.Core;

public static class Http
{
    public static HttpClient Create()
    {
        var client = new HttpClient(new SocketsHttpHandler
        {
            // Redirects are followed by hand so a login is never sent to a host it wasn't meant for.
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        })
        { Timeout = TimeSpan.FromSeconds(30), MaxResponseContentBufferSize = 20 * 1024 * 1024 }; // a feed bigger than 20 MB is a mistake
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Reminders/2.1");
        return client;
    }

    /// <summary>Sends a request built by <paramref name="make"/>, following up to 4 redirects.</summary>
    public static async Task<HttpResponseMessage> SendAsync(HttpClient client, Func<Uri, HttpRequestMessage> make,
        Uri url, Func<Uri, bool>? allowed, CancellationToken ct)
    {
        for (int hop = 0; hop < 5; hop++)
        {
            if (allowed is not null && !allowed(url))
                throw new UserError("Refusing to send your login to an unexpected address.");
            HttpResponseMessage response;
            try { response = await client.SendAsync(make(url), ct); }
            catch (HttpRequestException e) { throw new UserError("Network problem: " + e.Message); }
            catch (TaskCanceledException) when (!ct.IsCancellationRequested) { throw new UserError("The service took too long to answer."); }

            int code = (int)response.StatusCode;
            if ((code is 301 or 302 or 307 or 308) && response.Headers.Location is Uri next)
            {
                url = new Uri(url, next);
                response.Dispose();
                continue;
            }
            return response;
        }
        throw new UserError("Too many redirects.");
    }
}
