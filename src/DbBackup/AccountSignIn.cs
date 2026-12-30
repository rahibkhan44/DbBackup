using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace DbBackup;

/// <summary>
/// Lets a person sign in once in their own browser, and keeps the permission in a file.
/// This is the standard way for desktop apps: OAuth 2.0 with PKCE and a local address.
/// </summary>
internal sealed class AccountSignIn : IDisposable
{
    private const string Page = "<!doctype html><meta charset=utf-8><title>DbBackup</title><body style='font:18px system-ui;margin:15vh auto;max-width:28em;text-align:center'>";
    private readonly Web _web;
    private readonly Service _service;
    private readonly string _clientId;
    private readonly string? _clientSecret;
    private readonly string _file;
    private readonly SemaphoreSlim _turn = new(1, 1);
    private string? _accessToken;
    private DateTime _validUntil;

    public AccountSignIn(Web web, Service service, string clientId, string? clientSecret, string tokenFile)
    {
        if (string.IsNullOrWhiteSpace(clientId)) throw new ArgumentException("A client ID is required", nameof(clientId));
        if (string.IsNullOrWhiteSpace(tokenFile)) throw new ArgumentException("A token file is required", nameof(tokenFile));
        (_web, _service, _clientId, _clientSecret, _file) = (web, service, clientId, clientSecret, Path.GetFullPath(tokenFile));
    }

    /// <summary>What is different between Google and Microsoft.</summary>
    /// <param name="Name">Name for messages.</param>
    /// <param name="SignInAddress">Where the browser goes.</param>
    /// <param name="TokenAddress">Where the app gets its tokens.</param>
    /// <param name="Scope">What we ask for.</param>
    /// <param name="NeededScope">What the person must allow.</param>
    /// <param name="Host">Name of this computer in the local address.</param>
    /// <param name="Extra">Extra text for the sign-in address.</param>
    public sealed record Service(string Name, string SignInAddress, string TokenAddress, string Scope, string NeededScope, string Host, string Extra);

    public bool IsSignedIn => File.Exists(_file);

    public void Dispose() => _turn.Dispose();

    public async Task SignInAsync(Action<string>? openBrowser, CancellationToken cancellationToken)
    {
        var (state, verifier) = (RandomText(), RandomText());
        using var sha = SHA256.Create();
        var challenge = ToBase64Url(sha.ComputeHash(Encoding.ASCII.GetBytes(verifier)));

        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var redirect = $"http://{_service.Host}:{((IPEndPoint)listener.LocalEndpoint).Port}";
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(TimeSpan.FromMinutes(5));
            var answer = new TaskCompletionSource<Dictionary<string, string>>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var stop = limit.Token.Register(() => answer.TrySetCanceled());
            _ = ListenAsync(listener, state, answer);

            (openBrowser ?? OpenBrowser)($"{_service.SignInAddress}?" + Form(
                ("client_id", _clientId), ("redirect_uri", redirect), ("response_type", "code"), ("scope", _service.Scope),
                ("state", state), ("code_challenge", challenge), ("code_challenge_method", "S256")) + _service.Extra);

            Dictionary<string, string> values;
            try
            {
                values = await answer.Task.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new CloudBackupException("Nobody signed in within 5 minutes");
            }

            if (!values.TryGetValue("code", out var code))
            {
                throw new CloudBackupException(values.TryGetValue("error", out var error) && error == "access_denied"
                    ? $"The {_service.Name} sign-in was cancelled"
                    : $"{_service.Name} refused the sign-in: {(values.TryGetValue("error_description", out var why) ? why : error)}");
            }

            await _turn.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await GetTokensAsync(null, cancellationToken, ("grant_type", "authorization_code"), ("code", code), ("code_verifier", verifier), ("redirect_uri", redirect))
                    .ConfigureAwait(false);
            }
            finally
            {
                _turn.Release();
            }
        }
        finally
        {
            listener.Stop();
        }
    }

    /// <summary>A token for the next request. A new one is fetched when the old one is almost over.</summary>
    public async Task<string> AccessTokenAsync(CancellationToken cancellationToken)
    {
        await _turn.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_accessToken is null || DateTime.UtcNow > _validUntil)
            {
                var refreshToken = Load();
                await GetTokensAsync(refreshToken, cancellationToken, ("grant_type", "refresh_token"), ("refresh_token", refreshToken), ("scope", _service.Scope))
                    .ConfigureAwait(false);
            }

            return _accessToken!;
        }
        finally
        {
            _turn.Release();
        }
    }

    private async Task GetTokensAsync(string? oldRefreshToken, CancellationToken cancellationToken, params (string Name, string Value)[] values)
    {
        var body = Form([("client_id", _clientId), .. values, .. _clientSecret is null ? [] : new[] { ("client_secret", _clientSecret) }]);
        using var response = await _web.SendAsync(() => Task.FromResult(new HttpRequestMessage(HttpMethod.Post, _service.TokenAddress)
        {
            Content = new StringContent(body, Encoding.ASCII, "application/x-www-form-urlencoded"),
        }), cancellationToken).ConfigureAwait(false);

        var json = await Web.ReadJsonAsync(response).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            var error = Web.Text(json, "error");
            throw new CloudBackupException(oldRefreshToken is not null && error is "invalid_grant" or "interaction_required" or "consent_required"
                ? $"The {_service.Name} sign-in is no longer valid. Sign in again"
                : $"{_service.Name} refused the sign-in: {Web.Text(json, "error_description") ?? error ?? response.StatusCode.ToString()}");
        }

        // Google lets people switch off a permission on the sign-in page.
        if (Web.Text(json, "scope") is { } allowed && !allowed.Split(' ').Any(s => s.EndsWith(_service.NeededScope, StringComparison.OrdinalIgnoreCase)))
        {
            throw new CloudBackupException($"The permission to save files was not allowed. Sign in to {_service.Name} again and allow it");
        }

        // Microsoft sends a new refresh token every time, Google only the first time.
        var refreshToken = Web.Text(json, "refresh_token") ?? oldRefreshToken;
        if (Web.Text(json, "access_token") is not { } accessToken || refreshToken is null)
        {
            throw new CloudBackupException($"{_service.Name} did not send a permission that lasts. Sign in again");
        }

        if (refreshToken != oldRefreshToken) Save(refreshToken);
        var seconds = json.TryGetProperty("expires_in", out var expires) && expires.TryGetInt32(out var value) ? value : 300;
        (_accessToken, _validUntil) = (accessToken, DateTime.UtcNow.AddSeconds(seconds - 120));
    }

    // Browsers open extra connections that stay silent, so each one is handled separately.
    private static async Task ListenAsync(TcpListener listener, string state, TaskCompletionSource<Dictionary<string, string>> answer)
    {
        try
        {
            while (!answer.Task.IsCompleted) _ = AnswerAsync(await listener.AcceptTcpClientAsync().ConfigureAwait(false), state, answer);
        }
        catch (Exception e) when (e is SocketException or ObjectDisposedException or InvalidOperationException)
        {
            // The listener was stopped, because the sign-in is over.
        }
    }

    private static async Task AnswerAsync(TcpClient client, string state, TaskCompletionSource<Dictionary<string, string>> answer)
    {
        try
        {
            using (client)
            using (var stream = client.GetStream())
            using (var reader = new StreamReader(stream, Encoding.ASCII))
            {
                var first = await reader.ReadLineAsync().ConfigureAwait(false) ?? "";
                while (!string.IsNullOrEmpty(await reader.ReadLineAsync().ConfigureAwait(false)))
                {
                    // Skip the headers.
                }

                var parts = first.Split(' ');
                var values = parts.Length == 3 && parts[0] == "GET" ? Query(parts[1]) : [];

                // Without the right state, the request does not come from our own sign-in.
                var ours = values.TryGetValue("state", out var value) && value == state;
                var text = !ours ? "Not found" : values.ContainsKey("code") ? "Signed in. You can close this window." : "The sign-in was not finished. You can close this window.";
                var body = Encoding.UTF8.GetBytes(Page + text);
                var head = Encoding.ASCII.GetBytes($"HTTP/1.1 {(ours ? "200 OK" : "404 Not Found")}\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
                await stream.WriteAsync(head, 0, head.Length).ConfigureAwait(false);
                await stream.WriteAsync(body, 0, body.Length).ConfigureAwait(false);
                if (ours) answer.TrySetResult(values);
            }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException)
        {
            // The browser closed this connection. Another one can still bring the answer.
        }
    }

    private static Dictionary<string, string> Query(string address)
    {
        var values = new Dictionary<string, string>();
        var start = address.IndexOf('?');
        if (start < 0) return values;
        foreach (var pair in address.Substring(start + 1).Split('&'))
        {
            var parts = pair.Split(['='], 2);
            if (parts.Length == 2) values[Uri.UnescapeDataString(parts[0])] = Uri.UnescapeDataString(parts[1].Replace('+', ' '));
        }

        return values;
    }

    private static void OpenBrowser(string address)
    {
        using var process = Process.Start(new ProcessStartInfo(address) { UseShellExecute = true });
    }

    private string Load()
    {
        if (!IsSignedIn) throw new CloudBackupException($"Sign in to {_service.Name} first");
        try
        {
            var bytes = File.ReadAllBytes(_file);
            return Encoding.UTF8.GetString(OnWindows ? ProtectedData.Unprotect(bytes, null, DataProtectionScope.CurrentUser) : bytes);
        }
        catch (CryptographicException e)
        {
            throw new CloudBackupException($"The saved {_service.Name} sign-in belongs to another Windows user or computer. Sign in again", e);
        }
    }

    // On Windows only the same user can read it. On other systems the file permissions protect it.
    private void Save(string refreshToken)
    {
        var bytes = Encoding.UTF8.GetBytes(refreshToken);
        if (OnWindows) bytes = ProtectedData.Protect(bytes, null, DataProtectionScope.CurrentUser);
        Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
        var temporary = $"{_file}.{Guid.NewGuid():N}.tmp";
        try
        {
#if NET
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var stream = new FileStream(temporary, options)) stream.Write(bytes);
#else
            File.WriteAllBytes(temporary, bytes);
#endif
            if (File.Exists(_file)) File.Replace(temporary, _file, null);
            else File.Move(temporary, _file);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

#if NET
    [System.Runtime.Versioning.SupportedOSPlatformGuard("windows")]
#endif
    private static bool OnWindows => RuntimeInformation.IsOSPlatform(OSPlatform.Windows);

    private static string Form(params (string Name, string Value)[] values) =>
        string.Join("&", values.Select(v => $"{v.Name}={Uri.EscapeDataString(v.Value)}"));

    private static string RandomText()
    {
        var bytes = new byte[32];
        using var random = RandomNumberGenerator.Create();
        random.GetBytes(bytes);
        return ToBase64Url(bytes);
    }

    private static string ToBase64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
