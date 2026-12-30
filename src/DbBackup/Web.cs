using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;

namespace DbBackup;

/// <summary>Sends web requests, and tries again after short failures.</summary>
internal sealed class Web : IDisposable
{
    private const int MostTries = 6;
    private readonly HttpClient _client;

    public Web(HttpMessageHandler? handler)
    {
        // Redirects are followed by hand, so that a token is never sent to another address.
        _client = new HttpClient(handler ?? new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromMinutes(15) };
    }

    /// <summary>How long to wait before a new try. Tests make this shorter.</summary>
    public Func<int, TimeSpan> Wait { get; set; } = failures => TimeSpan.FromSeconds(Math.Pow(2, failures - 1));

    public void Dispose() => _client.Dispose();

    /// <summary>Returns the answer, also when it is a refusal. Throws only if the service cannot be reached.</summary>
    /// <param name="create">Creates the request. It is called again for every try.</param>
    /// <param name="cancellationToken">Stops the request.</param>
    public async Task<HttpResponseMessage> SendAsync(Func<Task<HttpRequestMessage>> create, CancellationToken cancellationToken)
    {
        for (var failures = 1; ; failures++)
        {
            var (response, error) = await TryOnceAsync(create, cancellationToken).ConfigureAwait(false);
            if (response is not null && !await IsShortFailureAsync(response).ConfigureAwait(false)) return response;
            if (failures == MostTries) return response ?? throw CannotReach(error!);
            var wait = response?.Headers.RetryAfter?.Delta ?? Wait(failures);
            response?.Dispose();
            await Task.Delay(wait, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Sends one part of a file to an upload address that remembers how much it has received.
    /// After a failure it asks for that position and continues from there.
    /// </summary>
    /// <param name="put">Creates the request that sends bytes.</param>
    /// <param name="askPosition">Creates the request that asks how much has arrived.</param>
    /// <param name="readPosition">Reads the next position from an answer, or null if the answer has none.</param>
    /// <param name="part">The bytes.</param>
    /// <param name="start">Position of the part in the file.</param>
    /// <param name="total">Size of the file.</param>
    /// <param name="cancellationToken">Stops the upload.</param>
    /// <returns>The final answer if it was the last part, or a refusal. Null when the next part can be sent.</returns>
    public async Task<HttpResponseMessage?> SendPartAsync(
        Func<Task<HttpRequestMessage>> put,
        Func<Task<HttpRequestMessage>> askPosition,
        Func<HttpResponseMessage, Task<long?>> readPosition,
        ArraySegment<byte> part,
        long start,
        long total,
        CancellationToken cancellationToken)
    {
        var position = start;
        var end = start + part.Count;
        for (var failures = 0; ;)
        {
            var skip = (int)(position - start);
            var (response, error) = await TryOnceAsync(async () =>
            {
                var request = await put().ConfigureAwait(false);
                request.Content = new ByteArrayContent(part.Array!, part.Offset + skip, part.Count - skip);
                request.Content.Headers.TryAddWithoutValidation("Content-Range", $"bytes {position}-{end - 1}/{total}");
                return request;
            }, cancellationToken).ConfigureAwait(false);

            var unsure = response is null
                || response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable
                || await IsShortFailureAsync(response).ConfigureAwait(false);
            if (unsure)
            {
                if (++failures == MostTries) return response ?? throw CannotReach(error!);
                response?.Dispose();
                await Task.Delay(Wait(failures), cancellationToken).ConfigureAwait(false);
                response = await SendAsync(askPosition, cancellationToken).ConfigureAwait(false);
            }

            if (await readPosition(response!).ConfigureAwait(false) is not { } next) return response;
            response!.Dispose();
            if (next == end && end < total) return null;
            if (next < start || next >= end) throw new CloudBackupException("The storage service lost a part of the upload. Try again");
            if (!unsure && next == position && ++failures == MostTries) throw new CloudBackupException("The storage service does not accept the file. Try again later");
            if (next > position) failures = 0;
            position = next;
        }
    }

    /// <summary>Opens a file, also if the service sends us to another address for it.</summary>
    public async Task<HttpResponseMessage> OpenAsync(Func<Task<HttpRequestMessage>> create, CancellationToken cancellationToken)
    {
        var response = await SendAsync(create, cancellationToken).ConfigureAwait(false);
        for (var hops = 0; hops < 5 && (int)response.StatusCode is 301 or 302 or 303 or 307 or 308 && response.Headers.Location is { } location; hops++)
        {
            var address = new Uri(response.RequestMessage!.RequestUri!, location);
            response.Dispose();
            response = await SendAsync(() => Task.FromResult(new HttpRequestMessage(HttpMethod.Get, address)), cancellationToken).ConfigureAwait(false);
        }

        return response;
    }

    public static async Task<JsonElement> ReadJsonAsync(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        try
        {
            using var json = JsonDocument.Parse(text);
            return json.RootElement.Clone();
        }
        catch (JsonException)
        {
            return default;
        }
    }

    public static StringContent Json(object value) => new(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json");

    public static string? Text(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var item) && item.ValueKind == JsonValueKind.String ? item.GetString() : null;

    /// <summary>The reason a service gives for a refusal, for services that answer with an "error" object.</summary>
    public static async Task<string> ReasonAsync(HttpResponseMessage response)
    {
        var json = await ReadJsonAsync(response).ConfigureAwait(false);
        var message = json.ValueKind == JsonValueKind.Object && json.TryGetProperty("error", out var error) ? Text(error, "message") : null;
        return message ?? $"{(int)response.StatusCode} {response.ReasonPhrase}";
    }

    private static CloudBackupException CannotReach(Exception e) =>
        new($"Cannot reach the storage service: {(e.InnerException ?? e).Message}", e);

    private async Task<(HttpResponseMessage? Response, Exception? Error)> TryOnceAsync(Func<Task<HttpRequestMessage>> create, CancellationToken cancellationToken)
    {
        using var request = await create().ConfigureAwait(false);
        try
        {
            return (await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false), null);
        }
        catch (Exception e) when (e is HttpRequestException or IOException or OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return (null, e);
        }
    }

    private static async Task<bool> IsShortFailureAsync(HttpResponseMessage response)
    {
        var status = (int)response.StatusCode;
        if (status is 408 or 429 or (>= 500 and not 501 and not 507)) return true;
        if (status != 403) return false;

        // Google uses 403 both for "slow down" and for "not allowed".
        await response.Content.LoadIntoBufferAsync().ConfigureAwait(false);
        var text = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        return text.IndexOf("rateLimitExceeded", StringComparison.OrdinalIgnoreCase) >= 0;
    }
}
