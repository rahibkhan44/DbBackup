using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;

namespace DbBackup;

/// <summary>
/// Keeps encrypted backups in a folder called "DbBackup" in the user's own Google Drive.
/// It can only see files that your app made, not the rest of the Drive.
/// </summary>
public sealed class GoogleDriveStorage : CloudStorage
{
    private const string Api = "https://www.googleapis.com/drive/v3/files";
    private const string FolderName = "DbBackup";
    private const string FolderType = "application/vnd.google-apps.folder";
    private const int PartLength = 10 * 1024 * 1024; // Google needs a multiple of 256 KiB.
    private readonly Web _web;
    private readonly AccountSignIn _account;
    private string? _folderId;

    /// <summary>Prepares the connection. Call <see cref="SignInAsync"/> once if <see cref="IsSignedIn"/> is false.</summary>
    /// <param name="clientId">The client ID of a "Desktop app" that you, the developer, made in the Google Cloud console.</param>
    /// <param name="clientSecret">The client secret that belongs to it.</param>
    /// <param name="tokenFile">Where to remember the sign-in. On Windows only the same Windows user can read it.</param>
    public GoogleDriveStorage(string clientId, string clientSecret, string tokenFile) : this(clientId, clientSecret, tokenFile, null)
    {
    }

    internal GoogleDriveStorage(string clientId, string clientSecret, string tokenFile, HttpMessageHandler? handler)
    {
        _web = new Web(handler);
        _account = new AccountSignIn(_web, new AccountSignIn.Service(
            "Google", "https://accounts.google.com/o/oauth2/v2/auth", "https://oauth2.googleapis.com/token",
            "https://www.googleapis.com/auth/drive.file", "/drive.file", "127.0.0.1", "&access_type=offline&prompt=consent"),
            clientId, clientSecret, tokenFile);
    }

    internal Web Web => _web;

    /// <summary>True if someone has signed in before. Google can still end a sign-in later.</summary>
    public bool IsSignedIn => _account.IsSignedIn;

    /// <summary>Opens the browser so the user can sign in and allow access. Needed only once.</summary>
    /// <param name="openBrowser">Gets the address instead, if you want to open or show it yourself.</param>
    /// <param name="cancellationToken">Stops waiting.</param>
    /// <exception cref="CloudBackupException">The user did not sign in.</exception>
    public Task SignInAsync(Action<string>? openBrowser = null, CancellationToken cancellationToken = default)
    {
        _folderId = null;
        return _account.SignInAsync(openBrowser, cancellationToken);
    }

    /// <inheritdoc />
    protected override void Dispose(bool disposing)
    {
        _account.Dispose();
        _web.Dispose();
    }

    internal override async Task UploadAsync(string name, IEnumerable<byte[]> pieces, long totalSize, CancellationToken cancellationToken)
    {
        var folder = await FolderIdAsync(cancellationToken).ConfigureAwait(false);
        Uri upload;
        using (var started = await RequestAsync(HttpMethod.Post, "https://www.googleapis.com/upload/drive/v3/files?uploadType=resumable", cancellationToken,
            new { name, parents = new[] { folder } }).ConfigureAwait(false))
        {
            upload = started.Headers.Location ?? throw new CloudBackupException("Google did not give an upload address");
        }

        async Task<HttpRequestMessage> Ask()
        {
            var request = await CreateAsync(HttpMethod.Put, upload.AbsoluteUri, cancellationToken).ConfigureAwait(false);
            request.Content = new ByteArrayContent([]);
            request.Content.Headers.TryAddWithoutValidation("Content-Range", $"bytes */{totalSize}");
            return request;
        }

        // The file only appears when the last part has arrived.
        long position = 0;
        foreach (var part in Parts(pieces, PartLength))
        {
            using var last = await _web.SendPartAsync(
                () => CreateAsync(HttpMethod.Put, upload.AbsoluteUri, cancellationToken), Ask, ReadPosition, part, position, totalSize, cancellationToken).ConfigureAwait(false);
            if (last is not null) await CheckAsync(last).ConfigureAwait(false);
            position += part.Count;
        }

        // 308 means "continue". "Range: bytes=0-42" means that 43 bytes have arrived, and no Range means none.
        static Task<long?> ReadPosition(HttpResponseMessage response)
        {
            if ((int)response.StatusCode != 308) return Task.FromResult<long?>(null);
            var range = response.Headers.TryGetValues("Range", out var values) ? values.First() : null;
            return Task.FromResult<long?>(range is null ? 0 : long.Parse(range.Substring(range.IndexOf('-') + 1), null) + 1);
        }
    }

    internal override async Task<Stream> OpenAsync(string name, CancellationToken cancellationToken)
    {
        // Google allows several files with one name. The list starts with the newest.
        var file = (await ListAsync(name, cancellationToken).ConfigureAwait(false)).FirstOrDefault(f => f.Name == name)
            ?? throw new CloudBackupException("There is no backup with this name in Google Drive");
        var response = await _web.OpenAsync(() => CreateAsync(HttpMethod.Get, $"{Api}/{file.Id}?alt=media", cancellationToken), cancellationToken).ConfigureAwait(false);
        await CheckAsync(response).ConfigureAwait(false);
        return await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
    }

    private protected override async Task<List<CloudFile>> ListAsync(string prefix, CancellationToken cancellationToken) =>
        await FindAsync($"'{await FolderIdAsync(cancellationToken).ConfigureAwait(false)}' in parents and trashed = false", cancellationToken).ConfigureAwait(false);

    private protected override async Task DeleteAsync(CloudFile file, CancellationToken cancellationToken) =>
        (await RequestAsync(HttpMethod.Delete, $"{Api}/{file.Id}", cancellationToken).ConfigureAwait(false)).Dispose();

    private async Task<string> FolderIdAsync(CancellationToken cancellationToken)
    {
        if (_folderId is not null) return _folderId;
        var found = await FindAsync($"name = '{FolderName}' and mimeType = '{FolderType}' and trashed = false", cancellationToken).ConfigureAwait(false);
        if (found.Count > 0) return _folderId = found[found.Count - 1].Id;
        using var response = await RequestAsync(HttpMethod.Post, Api, cancellationToken, new { name = FolderName, mimeType = FolderType }).ConfigureAwait(false);
        return _folderId = Web.Text(await Web.ReadJsonAsync(response).ConfigureAwait(false), "id") ?? throw new CloudBackupException("Google Drive did not create the folder");
    }

    private async Task<List<CloudFile>> FindAsync(string query, CancellationToken cancellationToken)
    {
        var files = new List<CloudFile>();
        string? next = null;
        do
        {
            var address = $"{Api}?q={Uri.EscapeDataString(query)}&orderBy={Uri.EscapeDataString("createdTime desc")}&pageSize=1000"
                + $"&fields={Uri.EscapeDataString("nextPageToken,files(id,name)")}" + (next is null ? "" : $"&pageToken={Uri.EscapeDataString(next)}");
            using var response = await RequestAsync(HttpMethod.Get, address, cancellationToken).ConfigureAwait(false);
            var json = await Web.ReadJsonAsync(response).ConfigureAwait(false);
            if (json.ValueKind != JsonValueKind.Object || !json.TryGetProperty("files", out var items)) throw new CloudBackupException("Google Drive sent an answer that is not a list");
            files.AddRange(items.EnumerateArray().Select(f => new CloudFile(Web.Text(f, "name")!, Web.Text(f, "id")!)));
            next = Web.Text(json, "nextPageToken");
        }
        while (next is not null);
        return files;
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
            throw new CloudBackupException(response.StatusCode == HttpStatusCode.Unauthorized
                ? "Google no longer accepts the sign-in. Sign in again"
                : $"Google Drive refused the request: {reason}");
        }
    }
}
