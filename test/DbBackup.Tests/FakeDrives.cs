using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace DbBackup.Tests;

/// <summary>
/// Pretends to be Google Drive or OneDrive, following the rules in their public documentation.
/// It refuses everything the real service would refuse, and it can break the connection on purpose.
/// </summary>
internal abstract class FakeDrive : HttpMessageHandler
{
    private readonly object _lock = new();
    private string _challenge = "";
    private string _refreshToken = "refresh-0";
    private string _accessToken = "none";
    private int _tokens;

    protected sealed record Session(string Name, long Total, MemoryStream Data);

    protected Dictionary<string, (string Name, byte[] Data)> Files { get; } = [];

    protected Dictionary<string, Session> Sessions { get; } = [];

    public IEnumerable<string> FileNames => Files.Values.Select(f => f.Name);

    public int UnfinishedUploads => Sessions.Count;

    /// <summary>What goes wrong for each part that is sent. An empty queue means nothing does.</summary>
    public Queue<Fault> Faults { get; } = new();

    public bool Revoked { get; set; }

    public bool PermissionSwitchedOff { get; set; }

    public bool RotatesTokens { get; init; }

    public int PageSize { get; init; } = 2;

    public enum Fault { None, LostBeforeArrival, AnswerLost, Busy, HalfArrived }

    protected abstract string TokenAddress { get; }

    protected abstract string Scope { get; }

    protected abstract HttpResponseMessage Handle(HttpRequestMessage request, string address, byte[] body);

    /// <summary>What a person does in the browser.</summary>
    public void SignIn(string address, bool allow = true)
    {
        var values = Values(new Uri(address).Query.TrimStart('?'));
        Check(values["response_type"] == "code" && values["code_challenge_method"] == "S256" && values["client_id"] == "client", "bad sign-in address");
        _challenge = values["code_challenge"];
        var answer = allow ? "code=the%2Fcode" : "error=access_denied";
        Task.Run(async () =>
        {
            using var browser = new HttpClient();
            // A browser also asks for an icon, and another program could guess the port.
            Check((await browser.GetAsync(values["redirect_uri"] + "/favicon.ico")).StatusCode == HttpStatusCode.NotFound, "icon");
            Check((await browser.GetAsync(values["redirect_uri"] + "/?code=evil&state=guess")).StatusCode == HttpStatusCode.NotFound, "wrong state");
            var page = await browser.GetStringAsync($"{values["redirect_uri"]}/?state={values["state"]}&{answer}");
            Check(page.Contains("close this window"), "page");
        });
    }

    public void ExpireAccessToken() => _accessToken = "expired";

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var body = request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync();
        lock (_lock)
        {
            var address = request.RequestUri!.AbsoluteUri;
            var response = address == TokenAddress ? Token(Values(Encoding.ASCII.GetString(body))) : Handle(request, address, body);
            response.RequestMessage = request;
            response.Content ??= new StringContent("");
            return response;
        }
    }

    protected bool HasToken(HttpRequestMessage request) => request.Headers.Authorization is { Scheme: "Bearer" } a && a.Parameter == _accessToken;

    protected static HttpResponseMessage Answer(int status, object? json = null)
    {
        var response = new HttpResponseMessage((HttpStatusCode)status);
        if (json is not null) response.Content = new StringContent(JsonSerializer.Serialize(json), Encoding.UTF8, "application/json");
        return response;
    }

    protected static Dictionary<string, string> Values(string text) => text.Split('&').Where(p => p.Contains('='))
        .ToDictionary(p => p.Substring(0, p.IndexOf('=')), p => Uri.UnescapeDataString(p.Substring(p.IndexOf('=') + 1)));

    protected static void Check(bool ok, string what)
    {
        if (!ok) throw new InvalidOperationException("The fake drive noticed a mistake: " + what);
    }

    /// <summary>Stores one part. Returns null if the connection "broke".</summary>
    protected void Receive(Session session, HttpRequestMessage request, byte[] body, int multiple, out Fault fault)
    {
        fault = Faults.Count > 0 ? Faults.Dequeue() : Fault.None;
        if (fault == Fault.LostBeforeArrival) throw new HttpRequestException("broken before");
        if (fault == Fault.Busy) return;

        var range = Regex.Match(request.Content!.Headers.GetValues("Content-Range").Single(), @"^bytes (\d+)-(\d+)/(\d+)$");
        var (start, end, total) = (long.Parse(range.Groups[1].Value), long.Parse(range.Groups[2].Value), long.Parse(range.Groups[3].Value));
        Check(total == session.Total && end - start + 1 == body.Length, "Content-Range does not match");
        Check(start == session.Data.Length, $"part starts at {start}, expected {session.Data.Length}");
        Check(end + 1 == total || body.Length % multiple == 0 || start % multiple != 0, "part has a wrong size");
        session.Data.Write(body, 0, fault == Fault.HalfArrived ? body.Length / 2 / multiple * multiple : body.Length);
    }

    private HttpResponseMessage Token(Dictionary<string, string> values)
    {
        Check(values["client_id"] == "client", "client_id");
        if (values["grant_type"] == "authorization_code")
        {
            using var sha = SHA256.Create();
            var hash = Convert.ToBase64String(sha.ComputeHash(Encoding.ASCII.GetBytes(values["code_verifier"]))).TrimEnd('=').Replace('+', '-').Replace('/', '_');
            Check(hash == _challenge && values["code"] == "the/code" && values["redirect_uri"].StartsWith("http://"), "code exchange");
            Revoked = false;
        }
        else if (Revoked || values["refresh_token"] != _refreshToken)
        {
            return Answer(400, new { error = "invalid_grant", error_description = "Token has been revoked." });
        }

        var first = values["grant_type"] == "authorization_code";
        _accessToken = $"access-{++_tokens}";
        var answer = new Dictionary<string, object> { ["access_token"] = _accessToken, ["expires_in"] = 3599, ["scope"] = PermissionSwitchedOff ? "openid" : Scope };
        if (first || RotatesTokens) answer["refresh_token"] = _refreshToken = $"refresh-{_tokens}";
        return Answer(200, answer);
    }
}

internal sealed class FakeGoogle : FakeDrive
{
    private const string Api = "https://www.googleapis.com/drive/v3/files";
    private readonly List<string> _folders = [];
    private int _ids;

    protected override string TokenAddress => "https://oauth2.googleapis.com/token";

    protected override string Scope => "https://www.googleapis.com/auth/drive.file";

    protected override HttpResponseMessage Handle(HttpRequestMessage request, string address, byte[] body)
    {
        if (!HasToken(request)) return Answer(401, new { error = new { message = "Invalid Credentials" } });
        var query = Values(request.RequestUri!.Query.TrimStart('?'));

        if (address.StartsWith("https://www.googleapis.com/upload/drive/v3/files?uploadType=resumable"))
        {
            if (request.Method == HttpMethod.Post)
            {
                var json = JsonDocument.Parse(body).RootElement;
                Check(_folders.Contains(json.GetProperty("parents")[0].GetString()!), "unknown folder");
                var id = $"s{++_ids}";
                Sessions[id] = new Session(json.GetProperty("name").GetString()!, -1, new MemoryStream());
                var started = Answer(200);
                started.Headers.Location = new Uri($"{address}&upload_id={id}");
                return started;
            }

            return Upload(request, body, query["upload_id"]);
        }

        if (address == Api && request.Method == HttpMethod.Post)
        {
            _folders.Add($"folder{++_ids}");
            return Answer(200, new { id = _folders.Last() });
        }

        if (request.Method == HttpMethod.Get && query.TryGetValue("q", out var q))
        {
            if (q.Contains("vnd.google-apps.folder")) return Answer(200, new { files = _folders.Select(f => new { id = f, name = "DbBackup" }) });
            Check(_folders.Any(f => q.StartsWith($"'{f}' in parents")), "list of another folder");
            var skip = query.TryGetValue("pageToken", out var token) ? int.Parse(token) : 0;
            var files = Files.Reverse().Skip(skip).Take(PageSize).Select(f => new { id = f.Key, name = f.Value.Name }).ToArray();
            return Answer(200, skip + PageSize < Files.Count ? new { files, nextPageToken = $"{skip + PageSize}" } : new { files });
        }

        var fileId = request.RequestUri.AbsolutePath.Split('/').Last();
        if (!Files.TryGetValue(fileId, out var file)) return Answer(404, new { error = new { message = "File not found" } });
        if (request.Method == HttpMethod.Delete)
        {
            Files.Remove(fileId);
            return Answer(204);
        }

        Check(query["alt"] == "media", "download");
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(file.Data) };
    }

    private HttpResponseMessage Upload(HttpRequestMessage request, byte[] body, string id)
    {
        if (!Sessions.TryGetValue(id, out var session)) return Files.ContainsKey(id) ? Answer(200, new { id }) : Answer(404);
        var range = request.Content!.Headers.GetValues("Content-Range").Single();
        var total = long.Parse(range.Substring(range.IndexOf('/') + 1));
        Sessions[id] = session = session with { Total = total };
        if (!range.StartsWith("bytes */"))
        {
            Receive(session, request, body, 256 * 1024, out var fault);
            if (fault == Fault.Busy) return Answer(403, new { error = new { message = "Slow down", errors = new[] { new { reason = "userRateLimitExceeded" } } } });
            Finish(id, session);
            if (fault == Fault.AnswerLost) throw new HttpRequestException("broken after");
        }

        if (Files.ContainsKey(id)) return Answer(200, new { id });
        var more = Answer(308);
        if (session.Data.Length > 0) more.Headers.TryAddWithoutValidation("Range", $"bytes=0-{session.Data.Length - 1}");
        return more;
    }

    private void Finish(string id, Session session)
    {
        if (session.Data.Length < session.Total) return;
        Files[id] = (session.Name, session.Data.ToArray());
        Sessions.Remove(id);
    }
}

internal sealed class FakeMicrosoft : FakeDrive
{
    private const string Folder = "https://graph.microsoft.com/v1.0/me/drive/special/approot";
    private int _ids;

    protected override string TokenAddress => "https://login.microsoftonline.com/common/oauth2/v2.0/token";

    protected override string Scope => "https://graph.microsoft.com/Files.ReadWrite.AppFolder";

    protected override HttpResponseMessage Handle(HttpRequestMessage request, string address, byte[] body)
    {
        if (address.StartsWith("https://up.1drv.com/"))
        {
            // The real service can answer 401 if a token is sent here.
            return request.Headers.Authorization is null ? Upload(request, body, address.Split('/').Last()) : Answer(401);
        }

        if (address.StartsWith("https://download.1drv.com/"))
        {
            Check(request.Headers.Authorization is null, "a token was sent to another address");
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Files[address.Split('/').Last()].Data) };
        }

        if (!HasToken(request)) return Answer(401, new { error = new { message = "expired" } });
        if (address == Folder) return Answer(200, new { id = "root" });
        if (address.StartsWith(Folder + "/children"))
        {
            var skip = Values(request.RequestUri!.Query.TrimStart('?')).TryGetValue("$skiptoken", out var token) ? int.Parse(token) : 0;
            var page = new Dictionary<string, object> { ["value"] = Files.Skip(skip).Take(PageSize).Select(f => new { id = f.Key, name = f.Value.Name }).ToArray() };
            if (skip + PageSize < Files.Count) page["@odata.nextLink"] = $"{Folder}/children?$skiptoken={skip + PageSize}";
            return Answer(200, page);
        }

        Check(address.StartsWith(Folder + ":/"), "address outside the app folder");
        var path = address.Substring(Folder.Length + 2);
        var name = Uri.UnescapeDataString(path.Split(':')[0]);
        var id = Files.FirstOrDefault(f => f.Value.Name == name).Key;
        if (path.EndsWith(":/createUploadSession"))
        {
            Check(Encoding.UTF8.GetString(body).Contains("\"@microsoft.graph.conflictBehavior\":\"fail\""), "conflict behavior");
            if (id is not null) return Answer(409, new { error = new { code = "nameAlreadyExists", message = "exists" } });
            Sessions[$"u{++_ids}"] = new Session(name, -1, new MemoryStream());
            return Answer(200, new { uploadUrl = $"https://up.1drv.com/u{_ids}" });
        }

        if (id is null) return Answer(404, new { error = new { message = "The resource could not be found." } });
        if (request.Method == HttpMethod.Delete)
        {
            Files.Remove(id);
            return Answer(204);
        }

        if (!path.EndsWith(":/content")) return Answer(200, new { id, name, size = Files[id].Data.Length });
        var redirect = Answer(302);
        redirect.Headers.Location = new Uri($"https://download.1drv.com/{id}");
        return redirect;
    }

    private HttpResponseMessage Upload(HttpRequestMessage request, byte[] body, string id)
    {
        if (!Sessions.TryGetValue(id, out var session)) return Answer(404, new { error = new { message = "The upload session was not found" } });
        if (request.Method == HttpMethod.Delete)
        {
            Sessions.Remove(id);
            return Answer(204);
        }

        if (request.Method == HttpMethod.Put)
        {
            var range = request.Content!.Headers.GetValues("Content-Range").Single();
            Sessions[id] = session = session with { Total = long.Parse(range.Substring(range.IndexOf('/') + 1)) };
            Check(body.Length < 60 * 1024 * 1024, "part is too big");
            Receive(session, request, body, 320 * 1024, out var fault);
            if (fault == Fault.Busy) return Answer(503);
            var complete = session.Data.Length == session.Total;
            if (complete)
            {
                Files[id] = (session.Name, session.Data.ToArray());
                Sessions.Remove(id);
            }

            if (fault == Fault.AnswerLost) throw new HttpRequestException("broken after");
            if (complete) return Answer(201, new { id });
            return Answer(202, new { nextExpectedRanges = new[] { $"{session.Data.Length}-" } });
        }

        return Answer(200, new { nextExpectedRanges = new[] { $"{session.Data.Length}-" } });
    }
}
