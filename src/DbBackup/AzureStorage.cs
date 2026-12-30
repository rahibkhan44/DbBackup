using System.Globalization;
using System.Net.Http;
using System.Text;
using System.Xml.Linq;

namespace DbBackup;

/// <summary>Keeps encrypted backups in an Azure Blob Storage container.</summary>
public sealed class AzureStorage : CloudStorage
{
    private const int SmallestPart = 16 * 1024 * 1024;
    private const int MostParts = 50_000; // A limit of Azure itself.
    private readonly Web _web;
    private readonly string _container;
    private readonly string _permission;

    /// <summary>Connects to your own container. Nothing is sent until you upload or download.</summary>
    /// <param name="containerLink">
    /// A "Blob SAS URL" of the container, from the Azure portal. It includes the permission, so keep it secret like a password.
    /// Uploading needs Create and Write, downloading needs Read, and deleting old backups needs List and Delete.
    /// </param>
    public AzureStorage(string containerLink) : this(containerLink, null)
    {
    }

    internal AzureStorage(string containerLink, HttpMessageHandler? handler)
    {
        // The link is a secret, so it is never repeated in an error.
        if (!Uri.TryCreate(containerLink, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http")
            || uri.AbsolutePath.Trim('/').Length == 0 || !uri.Query.Contains("sig="))
        {
            throw new ArgumentException("Use the Blob SAS URL of a container. It starts with https:// and contains sig=", nameof(containerLink));
        }

        _container = uri.GetLeftPart(UriPartial.Path).TrimEnd('/');
        _permission = uri.Query.TrimStart('?');
        _web = new Web(handler);
    }

    internal Web Web => _web;

    /// <inheritdoc />
    protected override void Dispose(bool disposing) => _web.Dispose();

    internal override async Task UploadAsync(string name, IEnumerable<byte[]> pieces, long totalSize, CancellationToken cancellationToken)
    {
        var ids = new List<string>();
        foreach (var part in Parts(pieces, PartSize(totalSize, SmallestPart, MostParts)))
        {
            var id = Convert.ToBase64String(Encoding.ASCII.GetBytes(ids.Count.ToString("D8", CultureInfo.InvariantCulture)));
            await SendAsync(HttpMethod.Put, name, $"comp=block&blockid={Uri.EscapeDataString(id)}", cancellationToken,
                () => new ByteArrayContent(part.Array!, part.Offset, part.Count)).ConfigureAwait(false);
            ids.Add(id);
        }

        // The file only appears now, when every part has arrived. Azure removes the parts of an unfinished upload after a week.
        var list = new XElement("BlockList", ids.Select(id => new XElement("Latest", id))).ToString();
        await SendAsync(HttpMethod.Put, name, "comp=blocklist", cancellationToken, () => new StringContent(list, Encoding.UTF8, "text/plain"), onlyIfNew: true)
            .ConfigureAwait(false);
    }

    internal override async Task<Stream> OpenAsync(string name, CancellationToken cancellationToken)
    {
        var response = await RequestAsync(HttpMethod.Get, name, "", cancellationToken).ConfigureAwait(false);
        return await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
    }

    private protected override async Task<List<CloudFile>> ListAsync(string prefix, CancellationToken cancellationToken)
    {
        var files = new List<CloudFile>();
        var next = "";
        do
        {
            using var response = await RequestAsync(HttpMethod.Get, "",
                $"restype=container&comp=list&prefix={Uri.EscapeDataString(prefix)}&marker={Uri.EscapeDataString(next)}", cancellationToken).ConfigureAwait(false);
            using var stream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
            var xml = XDocument.Load(stream).Root!;
            files.AddRange(xml.Descendants("Blob").Select(b => new CloudFile((string)b.Element("Name")!, "")));
            next = (string?)xml.Element("NextMarker") ?? "";
        }
        while (next.Length > 0);
        return files;
    }

    private protected override Task DeleteAsync(CloudFile file, CancellationToken cancellationToken) =>
        SendAsync(HttpMethod.Delete, file.Name, "", cancellationToken);

    private async Task SendAsync(
        HttpMethod method, string name, string query, CancellationToken cancellationToken, Func<HttpContent>? content = null, bool onlyIfNew = false) =>
        (await RequestAsync(method, name, query, cancellationToken, content, onlyIfNew).ConfigureAwait(false)).Dispose();

    private async Task<HttpResponseMessage> RequestAsync(
        HttpMethod method, string name, string query, CancellationToken cancellationToken, Func<HttpContent>? content = null, bool onlyIfNew = false)
    {
        var address = _container + (name.Length > 0 ? "/" + Uri.EscapeDataString(name) : "") + "?" + _permission + (query.Length > 0 ? "&" + query : "");
        var response = await _web.SendAsync(() =>
        {
            var request = new HttpRequestMessage(method, address) { Content = content?.Invoke() };
            if (onlyIfNew) request.Headers.TryAddWithoutValidation("If-None-Match", "*");
            return Task.FromResult(request);
        }, cancellationToken).ConfigureAwait(false);
        if (response.IsSuccessStatusCode) return response;

        using (response)
        {
            var code = response.Headers.TryGetValues("x-ms-error-code", out var codes) ? codes.First() : "";
            throw new CloudBackupException(code switch
            {
                "ContainerNotFound" => "The Azure container does not exist",
                "BlobNotFound" => "There is no backup with this name in the container",
                "BlobAlreadyExists" or "ConditionNotMet" => "A file with this name is already in the container",
                "AuthenticationFailed" or "AuthorizationFailure" =>
                    "Azure did not accept the link. It may be incomplete or expired, this computer's clock may be wrong, or the account blocks this network",
                "AuthorizationPermissionMismatch" => "The Azure link does not have the permission for this",
                _ => $"Azure refused the request: {(int)response.StatusCode} {code}",
            });
        }
    }
}
