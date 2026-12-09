using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Reminders.Core.Sources;

/// <summary>
/// Google sign-in (OAuth with PKCE, answered on a one-off 127.0.0.1 port) and the shared API helper.
/// Each person uses their own Google Cloud "Desktop app" client, so the app ships with no keys.
/// </summary>
public static class Google
{
    public const string AuthUrl = "https://accounts.google.com/o/oauth2/v2/auth";
    public const string TokenUrl = "https://oauth2.googleapis.com/token";
    public const string Scopes = "https://www.googleapis.com/auth/tasks https://www.googleapis.com/auth/calendar.readonly";
    private static readonly SemaphoreSlim TokenLock = new(1, 1);

    public static bool Configured(SourceContext c) =>
        !string.IsNullOrWhiteSpace(c.Settings.GoogleClientId) && !string.IsNullOrWhiteSpace(c.Secrets.GoogleClientSecret);

    public static bool Connected(SourceContext c) => Configured(c) && !string.IsNullOrEmpty(c.Secrets.GoogleRefreshToken);

    public static void Disconnect(SourceContext c)
    {
        c.Secrets.GoogleRefreshToken = null;
        c.Secrets.GoogleAccessToken = null;
        c.Secrets.GoogleExpiresUtc = default;
        c.SaveSecrets();
    }

    private static string B64Url(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /// <summary>Opens Google's sign-in page and waits (up to 5 minutes) for the browser to come back.</summary>
    public static async Task SignInAsync(SourceContext c, Action<string> openBrowser, CancellationToken ct)
    {
        if (!Configured(c)) throw new UserError("Enter your Google client ID and client secret first.");
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            string redirect = $"http://127.0.0.1:{port}/";
            string verifier = B64Url(RandomNumberGenerator.GetBytes(48));
            string challenge = B64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
            string state = B64Url(RandomNumberGenerator.GetBytes(16));
            var query = new Dictionary<string, string>
            {
                ["client_id"] = c.Settings.GoogleClientId!.Trim(),
                ["redirect_uri"] = redirect,
                ["response_type"] = "code",
                ["scope"] = Scopes,
                ["access_type"] = "offline",
                ["prompt"] = "consent",
                ["code_challenge"] = challenge,
                ["code_challenge_method"] = "S256",
                ["state"] = state,
            };
            openBrowser(AuthUrl + "?" + string.Join("&", query.Select(kv => kv.Key + "=" + Uri.EscapeDataString(kv.Value))));

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromMinutes(5));
            string? code = null;
            try
            {
                while (code is null)
                {
                    using var client = await listener.AcceptTcpClientAsync(timeout.Token);
                    try
                    {
                        using var stream = client.GetStream();
                        string target = await ReadRequestTarget(stream, timeout.Token);
                        var q = ParseQuery(target);
                        if (!q.TryGetValue("state", out var gotState)) { await Respond(stream, 404, "Not found."); continue; }
                        if (gotState != state) { await Respond(stream, 400, "This sign-in link is old. Go back to Reminders and try again."); continue; }
                        if (q.TryGetValue("error", out var err))
                        {
                            await Respond(stream, 200, "Google sign-in was cancelled. You can close this tab.");
                            throw new UserError($"Google sign-in was cancelled ({err}).");
                        }
                        if (!q.TryGetValue("code", out code)) { await Respond(stream, 400, "Google didn't send a sign-in code."); continue; }
                        await Respond(stream, 200, "Signed in to Google. You can close this tab and go back to Reminders.");
                    }
                    catch (Exception e) when (e is IOException or UriFormatException) { }
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new UserError("Google sign-in timed out. Try again.");
            }

            var token = await TokenRequest(c, new()
            {
                ["grant_type"] = "authorization_code",
                ["code"] = code,
                ["code_verifier"] = verifier,
                ["redirect_uri"] = redirect,
            }, ct);
            string? refresh = token["refresh_token"]?.GetValue<string>();
            if (string.IsNullOrEmpty(refresh)) throw new UserError("Google didn't return a long-term sign-in. Try connecting again.");
            c.Secrets.GoogleRefreshToken = refresh;
            StoreAccess(c, token);
            c.SaveSecrets();
        }
        finally { listener.Stop(); }
    }

    private static async Task<string> ReadRequestTarget(NetworkStream stream, CancellationToken ct)
    {
        var buffer = new byte[8192];
        int total = 0;
        while (total < buffer.Length)
        {
            int n = await stream.ReadAsync(buffer.AsMemory(total), ct);
            if (n == 0) break;
            total += n;
            if (Encoding.ASCII.GetString(buffer, 0, total).Contains("\r\n")) break;
        }
        string first = Encoding.ASCII.GetString(buffer, 0, total).Split("\r\n")[0];
        var parts = first.Split(' ');
        return parts.Length >= 2 ? parts[1] : "/";
    }

    internal static Dictionary<string, string> ParseQuery(string target)
    {
        var result = new Dictionary<string, string>();
        int q = target.IndexOf('?');
        if (q < 0) return result;
        foreach (var pair in target[(q + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var kv = pair.Split('=', 2);
            result[Uri.UnescapeDataString(kv[0].Replace('+', ' '))] = kv.Length > 1 ? Uri.UnescapeDataString(kv[1].Replace('+', ' ')) : "";
        }
        return result;
    }

    private static async Task Respond(NetworkStream stream, int status, string message)
    {
        string html = "<!doctype html><meta charset=utf-8><title>Reminders</title>" +
                      "<body style=\"font:16px system-ui;margin:3em;color:#1a1d23\"><h2>Reminders</h2><p>" +
                      WebUtility.HtmlEncode(message) + "</p></body>";
        byte[] body = Encoding.UTF8.GetBytes(html);
        string head = $"HTTP/1.1 {status} {(status == 200 ? "OK" : "Error")}\r\nContent-Type: text/html; charset=utf-8\r\n" +
                      $"Content-Length: {body.Length}\r\nConnection: close\r\nCache-Control: no-store\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(head));
        await stream.WriteAsync(body);
    }

    private static async Task<JsonObject> TokenRequest(SourceContext c, Dictionary<string, string> fields, CancellationToken ct)
    {
        fields["client_id"] = c.Settings.GoogleClientId!.Trim();
        fields["client_secret"] = c.Secrets.GoogleClientSecret!.Trim();
        using var response = await Http.SendAsync(c.Http,
            u => new HttpRequestMessage(HttpMethod.Post, u) { Content = new FormUrlEncodedContent(fields) },
            new Uri(TokenUrl),
            u => u.Scheme == Uri.UriSchemeHttps && u.Host.Equals("oauth2.googleapis.com", StringComparison.OrdinalIgnoreCase),
            ct);
        string text = await response.Content.ReadAsStringAsync(ct);
        JsonObject? payload = null;
        try { payload = JsonNode.Parse(text) as JsonObject; } catch (JsonException) { }
        if (!response.IsSuccessStatusCode || payload is null)
        {
            string err = payload?["error"]?.ToString() ?? ((int)response.StatusCode).ToString();
            if (err == "invalid_grant")
                throw new UserError("Your Google sign-in has expired. Open Settings and connect Google again.");
            throw new UserError("Google sign-in failed: " + (payload?["error_description"]?.ToString() ?? err));
        }
        return payload;
    }

    private static void StoreAccess(SourceContext c, JsonObject token)
    {
        c.Secrets.GoogleAccessToken = token["access_token"]?.GetValue<string>();
        int seconds = int.TryParse(token["expires_in"]?.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int n) && n > 60 ? n : 3600;
        c.Secrets.GoogleExpiresUtc = DateTime.UtcNow.AddSeconds(seconds - 60);
    }

    /// <param name="rejected">A token Google just refused (signed out elsewhere): get a new one instead of reusing it.</param>
    public static async Task<string> AccessTokenAsync(SourceContext c, CancellationToken ct, string? rejected = null)
    {
        if (!Connected(c)) throw new UserError("Google isn't connected. Open Settings to connect it.");
        await TokenLock.WaitAsync(ct);
        try
        {
            if (!string.IsNullOrEmpty(c.Secrets.GoogleAccessToken) && DateTime.UtcNow < c.Secrets.GoogleExpiresUtc
                && c.Secrets.GoogleAccessToken != rejected)
                return c.Secrets.GoogleAccessToken!;
            var token = await TokenRequest(c, new()
            {
                ["grant_type"] = "refresh_token",
                ["refresh_token"] = c.Secrets.GoogleRefreshToken!,
            }, ct);
            StoreAccess(c, token);
            string? access = c.Secrets.GoogleAccessToken;
            DateTime expires = c.Secrets.GoogleExpiresUtc;
            c.Store.Locked(() =>
            {
                var latest = c.Store.LoadSecrets(strict: true);
                latest.GoogleAccessToken = access;
                latest.GoogleExpiresUtc = expires;
                c.Store.SaveSecrets(latest);
            });
            return c.Secrets.GoogleAccessToken ?? throw new UserError("Google didn't return an access token.");
        }
        finally { TokenLock.Release(); }
    }

    public static async Task<JsonObject> Api(SourceContext c, HttpMethod method, string url, JsonObject? body, string service, CancellationToken ct)
    {
        string token = await AccessTokenAsync(c, ct);
        var first = await Send(token);
        if (first.StatusCode == HttpStatusCode.Unauthorized)
        {
            // The saved access token was cancelled early: get a fresh one once and try again.
            first.Dispose();
            token = await AccessTokenAsync(c, ct, rejected: token);
            first = await Send(token);
        }
        using var response = first;
        string text = await response.Content.ReadAsStringAsync(ct);
        JsonObject? payload = null;
        try { payload = text.Length > 0 ? JsonNode.Parse(text) as JsonObject : new JsonObject(); } catch (JsonException) { }
        if (!response.IsSuccessStatusCode)
        {
            string msg = payload?["error"]?["message"]?.ToString() ?? $"HTTP {(int)response.StatusCode}";
            throw new UserError($"{service}: {msg}");
        }
        return payload ?? new JsonObject();

        Task<HttpResponseMessage> Send(string bearer) => Http.SendAsync(c.Http, u =>
        {
            var m = new HttpRequestMessage(method, u);
            m.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
            if (body is not null) m.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
            return m;
        }, new Uri(url), u => u.Scheme == Uri.UriSchemeHttps && (u.Host.Equals("googleapis.com", StringComparison.OrdinalIgnoreCase)
                                                                 || u.Host.EndsWith(".googleapis.com", StringComparison.OrdinalIgnoreCase)), ct);
    }

    public static string Q(string s) => Uri.EscapeDataString(s);

    public static string Rfc3339(DateTime local) =>
        Ics.ToUtc(local).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
}

/// <summary>Google Tasks: read, add and tick off. The Tasks API keeps only the date, not the time.</summary>
public sealed class GoogleTasksSource : ISource
{
    public const string Api = "https://tasks.googleapis.com/tasks/v1";
    public string Id => SourceIds.GoogleTasks;
    public bool CanAdd => true;
    public bool CanEdit => true;
    public bool IsEnabled(SourceContext c) => Google.Connected(c) && c.Settings.ShowGoogleTasks;

    public async Task<List<ItemList>> ListsAsync(SourceContext c, CancellationToken ct)
    {
        var lists = new List<ItemList>();
        string? page = null;
        do
        {
            var data = await Google.Api(c, HttpMethod.Get, $"{Api}/users/@me/lists?maxResults=100" + (page is null ? "" : "&pageToken=" + Google.Q(page)), null, "Google Tasks", ct);
            foreach (var it in data["items"]?.AsArray() ?? new JsonArray())
                lists.Add(new ItemList { Source = Id, Id = it!["id"]!.ToString(), Name = it["title"]?.ToString() ?? "Tasks", Writable = true });
            page = data["nextPageToken"]?.ToString();
        } while (!string.IsNullOrEmpty(page));
        return lists;
    }

    public async Task<FetchResult> FetchAsync(SourceContext c, CancellationToken ct)
    {
        var lists = await ListsAsync(c, ct);
        var perList = await Task.WhenAll(lists.Select(async list =>
        {
            var found = new List<Item>();
            string? page = null;
            do
            {
                var data = await Google.Api(c, HttpMethod.Get,
                    $"{Api}/lists/{Google.Q(list.Id)}/tasks?maxResults=100&showCompleted=false&showHidden=false" +
                    (page is null ? "" : "&pageToken=" + Google.Q(page)), null, "Google Tasks", ct);
                foreach (var it in data["items"]?.AsArray() ?? new JsonArray())
                {
                    string title = it!["title"]?.ToString() ?? "";
                    if (it["status"]?.ToString() == "completed" || title.Trim().Length == 0) continue;
                    string? due = it["due"]?.ToString();
                    DateTime? when = due is { Length: >= 10 } && DateTime.TryParseExact(due[..10], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null;
                    found.Add(new Item
                    {
                        Source = Id, ListId = list.Id, ListName = list.Name, Id = it["id"]!.ToString(), Title = title,
                        Notes = it["notes"]?.ToString() ?? "", When = when, AllDay = true, Kind = ItemKind.Task,
                        CanComplete = true, Url = it["webViewLink"]?.ToString(),
                    });
                }
                page = data["nextPageToken"]?.ToString();
            } while (!string.IsNullOrEmpty(page));
            return found;
        }));
        return new FetchResult(lists, perList.SelectMany(x => x).ToList());
    }

    public async Task<Item> AddAsync(SourceContext c, string? listId, NewItem item, CancellationToken ct)
    {
        listId ??= string.IsNullOrEmpty(c.Settings.GoogleTasksListId) ? "@default" : c.Settings.GoogleTasksListId;
        var body = new JsonObject { ["title"] = item.Title };
        if (!string.IsNullOrWhiteSpace(item.Notes)) body["notes"] = item.Notes;
        if (item.When is When w) body["due"] = w.At.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + "T00:00:00.000Z";
        var made = await Google.Api(c, HttpMethod.Post, $"{Api}/lists/{Google.Q(listId)}/tasks", body, "Google Tasks", ct);
        string listName = "Google Tasks";
        if (listId != "@default")
        {
            try { listName = (await ListsAsync(c, ct)).FirstOrDefault(l => l.Id == listId)?.Name ?? listName; }
            catch (UserError) { } // only the label; the task is already added
        }
        return new Item
        {
            Source = Id, ListId = listId, ListName = listName, Id = made["id"]?.ToString() ?? "", Title = item.Title,
            Notes = item.Notes, When = item.When?.At.Date, AllDay = true, Kind = ItemKind.Task, CanComplete = true,
        };
    }

    public Task SetDoneAsync(SourceContext c, Item item, bool done, CancellationToken ct)
    {
        var body = done ? new JsonObject { ["status"] = "completed" }
                        : new JsonObject { ["status"] = "needsAction", ["completed"] = null };
        return Google.Api(c, HttpMethod.Patch, $"{Api}/lists/{Google.Q(item.ListId)}/tasks/{Google.Q(item.Id)}", body, "Google Tasks", ct);
    }

    public async Task<Item> UpdateAsync(SourceContext c, Item item, ReminderEdit edit, CancellationToken ct)
    {
        var body = new JsonObject
        {
            ["title"] = edit.Title,
            ["notes"] = edit.Notes,
            ["due"] = edit.When is When w ? w.At.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + "T00:00:00.000Z" : null,
        };
        await Google.Api(c, HttpMethod.Patch, $"{Api}/lists/{Google.Q(item.ListId)}/tasks/{Google.Q(item.Id)}", body, "Google Tasks", ct);
        var updated = item.Copy();
        updated.Title = edit.Title; updated.Notes = edit.Notes; updated.When = edit.When?.At.Date; updated.AllDay = true;
        return updated;
    }

    public Task DeleteAsync(SourceContext c, Item item, CancellationToken ct) =>
        Google.Api(c, HttpMethod.Delete, $"{Api}/lists/{Google.Q(item.ListId)}/tasks/{Google.Q(item.Id)}", null, "Google Tasks", ct);
}

/// <summary>Google Calendar: upcoming events from the calendars you have switched on in Google. Read only.</summary>
public sealed class GoogleCalendarSource : ISource
{
    public const string Api = "https://www.googleapis.com/calendar/v3";
    public string Id => SourceIds.GoogleCalendar;
    public bool CanAdd => false;
    public bool IsEnabled(SourceContext c) => Google.Connected(c) && c.Settings.ShowGoogleCalendar;

    public async Task<FetchResult> FetchAsync(SourceContext c, CancellationToken ct)
    {
        var calendars = new List<ItemList>();
        string? page = null;
        do
        {
            var data = await Google.Api(c, HttpMethod.Get, $"{Api}/users/me/calendarList?minAccessRole=reader&maxResults=250" +
                                                          (page is null ? "" : "&pageToken=" + Google.Q(page)), null, "Google Calendar", ct);
            foreach (var it in data["items"]?.AsArray() ?? new JsonArray())
            {
                bool selected = it!["selected"]?.GetValue<bool>() ?? false, primary = it["primary"]?.GetValue<bool>() ?? false;
                if (!selected && !primary) continue;
                calendars.Add(new ItemList { Source = Id, Id = it["id"]!.ToString(), Name = it["summaryOverride"]?.ToString() ?? it["summary"]?.ToString() ?? "Calendar" });
            }
            page = data["nextPageToken"]?.ToString();
        } while (!string.IsNullOrEmpty(page));

        var now = c.Now();
        DateTime from = now.Date, to = now.Date.AddDays(Math.Clamp(c.Settings.EventDaysAhead, 1, 90));
        var perCal = await Task.WhenAll(calendars.Select(async cal =>
        {
            var found = new List<Item>();
            var all = new List<JsonNode?>();
            try
            {
                string? next = null;
                do
                {
                    var events = await Google.Api(c, HttpMethod.Get,
                        $"{Api}/calendars/{Google.Q(cal.Id)}/events?singleEvents=true&orderBy=startTime&maxResults=250" +
                        $"&timeMin={Google.Q(Google.Rfc3339(from))}&timeMax={Google.Q(Google.Rfc3339(to))}" +
                        (next is null ? "" : "&pageToken=" + Google.Q(next)), null, "Google Calendar", ct);
                    all.AddRange((events["items"]?.AsArray() ?? new JsonArray()).Select(e => e?.DeepClone()));
                    next = events["nextPageToken"]?.ToString();
                } while (!string.IsNullOrEmpty(next));
            }
            catch (UserError e) when (calendars.Count > 1)
            {
                return (cal, found, error: (string?)$"\"{cal.Name}\": {e.Message}"); // one broken shared calendar doesn't hide the others
            }
            foreach (var ev in all)
            {
                if (ev!["status"]?.ToString() == "cancelled") continue;
                var start = ev["start"];
                DateTime? when = null;
                bool allDay = false;
                if (start?["dateTime"]?.ToString() is string dt && DateTimeOffset.TryParse(dt, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dto))
                    when = Ics.Local(dto.ToLocalTime().DateTime);
                else if (start?["date"]?.ToString() is string d && DateTime.TryParseExact(d, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
                { when = day; allDay = true; }
                if (when is null) continue;
                string title = ev["summary"]?.ToString() ?? "";
                found.Add(new Item
                {
                    Source = Id, ListId = cal.Id, ListName = cal.Name, Id = cal.Id + "|" + ev["id"], Title = title.Trim().Length > 0 ? title : "(No title)",
                    Notes = ev["description"]?.ToString() ?? "", When = when, AllDay = allDay, Kind = ItemKind.Event,
                    CanComplete = false, Url = ev["htmlLink"]?.ToString(),
                });
            }
            return (cal, found, error: (string?)null);
        }));
        var failed = perCal.Where(x => x.error is not null).ToList();
        if (failed.Count == 0) return new FetchResult(calendars, perCal.SelectMany(x => x.found).ToList());
        if (failed.Count == perCal.Length) throw new UserError("Google Calendar: none of your calendars could be read.");
        // Reported, and the app keeps what the broken calendar showed last time instead of quietly dropping it.
        return new FetchResult(calendars, perCal.SelectMany(x => x.found).ToList(),
            string.Join(" ", failed.Select(x => x.error)) + " Your other calendars are up to date.", failed.Select(x => x.cal).ToList());
    }

    public Task<Item> AddAsync(SourceContext c, string? listId, NewItem item, CancellationToken ct) =>
        throw new UserError("Reminders only reads Google Calendar.");

    public Task SetDoneAsync(SourceContext c, Item item, bool done, CancellationToken ct) =>
        throw new UserError("Calendar events can't be ticked off.");
}
