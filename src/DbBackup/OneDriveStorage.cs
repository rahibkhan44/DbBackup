using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;

namespace DbBackup;

/// <summary>
/// Keeps encrypted backups in your app's own folder in the user's OneDrive, under "Apps".
/// It cannot see the rest of the OneDrive.
/// </summary>
public sealed class OneDriveStorage : CloudStorage
{
    private const string Folder = "https://graph.microsoft.com/v1.0/me/drive/special/approot";
    private const int PartLength = 10 * 1024 * 1024; // OneDrive needs a multiple of 320 KiB.
    private readonly Web _web;
    private readonly AccountSignIn _account;

    /// <summary>Prepares the connection. Call <see cref="SignInAsync"/> once if <see cref="IsSignedIn"/> is false.</summary>
    /// <param name="clientId">
    /// The application ID that you, the developer, made in Microsoft Entra. Its type is "Mobile and desktop applications",
    /// its redirect address is <c>http://localhost</c>, and it needs the permission <c>Files.ReadWrite.AppFolder</c>.
    /// </param>
    /// <param name="tokenFile">Where to remember the sign-in. On Windows only the same Windows user can read it.</param>
    public OneDriveStorage(string clientId, string tokenFile) : this(clientId, tokenFile, null)
    {
    }

    internal OneDriveStorage(string clientId, string tokenFile, HttpMessageHandler? handler)
    {
        const string Address = "https://login.microsoftonline.com/common/oauth2/v2.0/";
        _web = new Web(handler);
        _account = new AccountSignIn(_web, new AccountSignIn.Service(
            "Microsoft", Address + "authorize", Address + "token",
            "https://graph.microsoft.com/Files.ReadWrite.AppFolder offline_access", "Files.ReadWrite.AppFolder", "localhost", "&response_mode=query&prompt=select_account"),
            clientId, null, tokenFile);
    }

    internal Web Web => _web;

    /// <summary>True if someone has signed in before. Microsoft can still end a sign-in later.</summary>
    public bool IsSignedIn => _account.IsSignedIn;

    /// <summary>Opens the browser so the user can sign in and allow access. Needed only once.</summary>
    /// <param name="openBrowser">Gets the address instead, if you want to open or show it yourself.</param>
    /// <param name="cancellationToken">Stops waiting.</param>
    /// <exception cref="CloudBackupException">The user did not sign in.</exception>
    public Task SignInAsync(Action<string>? openBrowser = null, CancellationToken cancellationToken = default) =>
        _account.SignInAsync(openBrowser, cancellationToken);

    /// <inheritdoc />
    protected override void Dispose(bool disposing)
    {
        _account.Dispose();
        _web.Dispose();
    }

    internal override async Task UploadAsync(string name, IEnumerable<byte[]> pieces, long totalSize, CancellationToken cancellationToken)
    {
        // Asking for the folder creates it the first time.
        (await RequestAsync(HttpMethod.Get, Folder, cancellationToken).ConfigureAwait(false)).Dispose();

        string upload;
        using (var started = await RequestAsync(HttpMethod.Post, $"{PathOf(name)}:/createUploadSession", cancellationToken,
            new Dictionary<string, object> { ["item"] = new Dictionary<string, object> { ["@microsoft.graph.conflictBehavior"] = "fail" } }).ConfigureAwait(false))
        {
            upload = Web.Text(await Web.ReadJsonAsync(started).ConfigureAwait(false), "uploadUrl") ?? throw new CloudBackupException("OneDrive did not give an upload address");
        }

        // The upload address is itself the permission. Microsoft refuses a token here.
        Task<HttpRequestMessage> To(HttpMethod method) => Task.FromResult(new HttpRequestMessage(method, upload));
        long position = 0;
        try
        {
            // The file only appears when the last part has arrived.
            foreach (var part in Parts(pieces, PartLength))
            {
                using var last = await _web.SendPartAsync(
                    () => To(HttpMethod.Put), () => To(HttpMethod.Get), ReadPosition, part, position, totalSize, cancellationToken).ConfigureAwait(false);
                position += part.Count;
                if (last is null) continue;

                // If the last answer was lost, the upload address is already gone although the file is complete.
                var finished = last.StatusCode == HttpStatusCode.NotFound && position == totalSize
                    && await SizeAsync(name, cancellationToken).ConfigureAwait(false) == totalSize;
                if (!finished) await CheckAsync(last).ConfigureAwait(false);
            }
        }
        catch
        {
            await TryCancelAsync(upload).ConfigureAwait(false);
            throw;
        }

        // "nextExpectedRanges": ["26-"] means that 26 bytes have arrived.
        static async Task<long?> ReadPosition(HttpResponseMessage response)
        {
            if (!response.IsSuccessStatusCode) return null;
            await response.Content.LoadIntoBufferAsync().ConfigureAwait(false);
            var json = await Web.ReadJsonAsync(response).ConfigureAwait(false);
            if (json.ValueKind != JsonValueKind.Object || !json.TryGetProperty("nextExpectedRanges", out var ranges) || ranges.GetArrayLength() == 0) return null;
            return long.Parse(ranges[0].GetString()!.Split('-')[0], null);
        }
    }

    internal override async Task<Stream> OpenAsync(string name, CancellationToken cancellationToken)
    {
        var response = await _web.OpenAsync(() => CreateAsync(HttpMethod.Get, $"{PathOf(name)}:/content", cancellationToken), cancellationToken).ConfigureAwait(false);
        await CheckAsync(response).ConfigureAwait(false);
        return await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
    }

    private protected override async Task<List<CloudFile>> ListAsync(string prefix, CancellationToken cancellationToken)
    {
        var files = new List<CloudFile>();
        string? next = $"{Folder}/children?$select=id,name&$top=200";
        while (next is not null)
        {
            using var response = await RequestAsync(HttpMethod.Get, next, cancellationToken).ConfigureAwait(false);
            var json = await Web.ReadJsonAsync(response).ConfigureAwait(false);
            if (json.ValueKind != JsonValueKind.Object || !json.TryGetProperty("value", out var items)) throw new CloudBackupException("OneDrive sent an answer that is not a list");
            files.AddRange(items.EnumerateArray().Select(f => new CloudFile(Web.Text(f, "name")!, Web.Text(f, "id")!)));
            next = Web.Text(json, "@odata.nextLink");
        }

        return files;
    }

    private protected override async Task DeleteAsync(CloudFile file, CancellationToken cancellationToken) =>
        (await RequestAsync(HttpMethod.Delete, PathOf(file.Name), cancellationToken).ConfigureAwait(false)).Dispose();

    private static string PathOf(string name) => $"{Folder}:/{Uri.EscapeDataString(name)}";

    private async Task<long?> SizeAsync(string name, CancellationToken cancellationToken)
    {
        using var response = await RequestAsync(HttpMethod.Get, PathOf(name), cancellationToken).ConfigureAwait(false);
        var json = await Web.ReadJsonAsync(response).ConfigureAwait(false);
        return json.ValueKind == JsonValueKind.Object && json.TryGetProperty("size", out var size) ? size.GetInt64() : null;
    }

    private async Task TryCancelAsync(string upload)
    {
        try
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            (await _web.SendAsync(() => Task.FromResult(new HttpRequestMessage(HttpMethod.Delete, upload)), limit.Token).ConfigureAwait(false)).Dispose();
        }
        catch (Exception e) when (e is CloudBackupException or OperationCanceledException)
        {
            // The first error matters more. OneDrive removes unfinished uploads by itself.
        }
    }

    private async Task<HttpRequestMessage> CreateAsync(HttpMethod method, string address, CancellationToken cancellationToken)
    {
        var request = new HttpRequestMessage(method, address);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await _account.AccessTokenAsync(cancellationToken).ConfigureAwait(false));
        return request;
    }

    private async Task<HttpResponseMessage> RequestAsync(HttpMethod method, string address, CancellationToken cancellationToken, object? json = null)
    {
        var response = await _web.SendAsync(async () =>
        {
            var request = await CreateAsync(method, address, cancellationToken).ConfigureAwait(false);
            if (json is not null) request.Content = Web.Json(json);
            return request;
        }, cancellationToken).ConfigureAwait(false);
        await CheckAsync(response).ConfigureAwait(false);
        return response;
    }

    private static async Task CheckAsync(HttpResponseMessage response)
    {
        if (response.IsSuccessStatusCode) return;
        using (response)
        {
            var reason = await Web.ReasonAsync(response).ConfigureAwait(false);
            throw new CloudBackupException((int)response.StatusCode switch
            {
                401 => "Microsoft no longer accepts the sign-in. Sign in again",
                404 => "There is no backup with this name in OneDrive",
                409 => "A file with this name is already in OneDrive",
                507 => "The OneDrive is full",
                _ => $"OneDrive refused the request: {reason}",
            });
        }
    }
}
