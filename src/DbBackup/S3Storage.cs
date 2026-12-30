using System.Net;
using System.Text.RegularExpressions;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;

namespace DbBackup;

/// <summary>
/// Keeps encrypted backups in S3 storage, such as Amazon S3, Cloudflare R2 or Backblaze B2.
/// Create one and use it for all your backups.
/// </summary>
public sealed class S3Storage : IDisposable
{
    private const int SmallestPart = 16 * 1024 * 1024;
    private const int MostParts = 10_000; // A limit of S3 itself.
    private readonly AmazonS3Client _client;
    private readonly string _bucket;

    /// <summary>Connects to your own storage. Nothing is sent until you upload or download.</summary>
    /// <param name="address">
    /// The service's address without the bucket name, such as <c>https://s3.eu-west-1.amazonaws.com</c>
    /// or <c>https://ACCOUNT.r2.cloudflarestorage.com</c>.
    /// </param>
    /// <param name="bucket">The bucket. It must already exist.</param>
    /// <param name="accessKey">Access key ID.</param>
    /// <param name="secretKey">Secret key. Do not write it in your code.</param>
    /// <param name="region">Only needed if your service uses a region that is not in its address.</param>
    public S3Storage(string address, string bucket, string accessKey, string secretKey, string? region = null)
    {
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http"))
        {
            throw new ArgumentException("The address must start with https://", nameof(address));
        }

        if (uri.AbsolutePath != "/") throw new ArgumentException("The address must not include the bucket name", nameof(address));
        if (string.IsNullOrWhiteSpace(bucket)) throw new ArgumentException("A bucket name is required", nameof(bucket));
        if (string.IsNullOrWhiteSpace(accessKey)) throw new ArgumentException("An access key is required", nameof(accessKey));
        if (string.IsNullOrWhiteSpace(secretKey)) throw new ArgumentException("A secret key is required", nameof(secretKey));

        _bucket = bucket;
        _client = new AmazonS3Client(new BasicAWSCredentials(accessKey, secretKey), new AmazonS3Config
        {
            ServiceURL = address,
            AuthenticationRegion = region ?? RegionOf(uri.Host),
            ForcePathStyle = true,
            // Newer checksum headers are not understood by every S3 service. Each part is signed with its SHA-256 instead.
            RequestChecksumCalculation = RequestChecksumCalculation.WHEN_REQUIRED,
            ResponseChecksumValidation = ResponseChecksumValidation.WHEN_REQUIRED,
            MaxErrorRetry = 5,
        });
    }

    /// <summary>
    /// Deletes old backups of one database from the bucket. Only files that DbBackup made and named are deleted.
    /// The key needs permission to list and delete. For more safety, use a key that cannot delete
    /// and let a lifecycle rule of your storage service remove old files.
    /// </summary>
    /// <param name="database">The database name.</param>
    /// <param name="keepDays">Backups younger than this stay.</param>
    /// <param name="keepAtLeast">This many of the newest backups always stay, whatever their age.</param>
    /// <param name="cancellationToken">Stops the work.</param>
    /// <returns>The names of the deleted files.</returns>
    /// <exception cref="CloudBackupException">The storage service refused or could not be reached.</exception>
    public async Task<IReadOnlyList<string>> DeleteOldAsync(
        string database, int keepDays, int keepAtLeast = 3, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(database)) throw new ArgumentException("A database name is required", nameof(database));
        try
        {
            var names = new List<string>();
            var request = new ListObjectsV2Request { BucketName = _bucket, Prefix = OldBackups.SafeName(database) + "_" };
            ListObjectsV2Response page;
            do
            {
                page = await _client.ListObjectsV2Async(request, cancellationToken).ConfigureAwait(false);
                names.AddRange((page.S3Objects ?? []).Select(o => o.Key));
                request.ContinuationToken = page.NextContinuationToken;
            }
            while (page.IsTruncated == true);

            var old = OldBackups.Choose(names, database, keepDays, keepAtLeast, DateTime.Now);
            foreach (var name in old) await _client.DeleteObjectAsync(_bucket, name, cancellationToken).ConfigureAwait(false);
            return old;
        }
        catch (Exception e) when (Explain(e) is not null)
        {
            throw new CloudBackupException(Explain(e)!, e);
        }
    }

    /// <inheritdoc />
    public void Dispose() => _client.Dispose();

    internal static string RegionOf(string host)
    {
        if (host.EndsWith(".r2.cloudflarestorage.com", StringComparison.OrdinalIgnoreCase)) return "auto";
        var match = Regex.Match(host, @"^s3[.-]([a-z]+(?:-[a-z0-9]+)+)\.", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        return match.Success ? match.Groups[1].Value : "us-east-1";
    }

    internal static int PartSize(long totalSize) => (int)Math.Max(SmallestPart, (totalSize + MostParts - 1) / MostParts);

    internal async Task UploadAsync(string name, IEnumerable<byte[]> pieces, long totalSize, CancellationToken cancellationToken)
    {
        string? uploadId = null;
        try
        {
            uploadId = (await _client.InitiateMultipartUploadAsync(
                new InitiateMultipartUploadRequest { BucketName = _bucket, Key = name }, cancellationToken).ConfigureAwait(false)).UploadId;

            var done = new List<PartETag>();
            var part = new byte[PartSize(totalSize)];
            var used = 0;
            foreach (var piece in pieces)
            {
                for (var taken = 0; taken < piece.Length;)
                {
                    var count = Math.Min(piece.Length - taken, part.Length - used);
                    Buffer.BlockCopy(piece, taken, part, used, count);
                    taken += count;
                    used += count;
                    if (used < part.Length) continue;
                    done.Add(await SendPartAsync(name, uploadId, done.Count + 1, part, used, cancellationToken).ConfigureAwait(false));
                    used = 0;
                }
            }

            if (used > 0) done.Add(await SendPartAsync(name, uploadId, done.Count + 1, part, used, cancellationToken).ConfigureAwait(false));

            // The file only appears in the bucket now, when every part has arrived.
            await _client.CompleteMultipartUploadAsync(
                new CompleteMultipartUploadRequest { BucketName = _bucket, Key = name, UploadId = uploadId, PartETags = done }, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception e)
        {
            if (uploadId is not null) await TryAbortAsync(name, uploadId).ConfigureAwait(false);
            if (Explain(e) is { } message) throw new CloudBackupException(message, e);
            throw;
        }
    }

    internal async Task DownloadAsync(string name, string password, Stream output, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await _client.GetObjectAsync(_bucket, name, cancellationToken).ConfigureAwait(false);
            using var stop = cancellationToken.Register(response.Dispose);
            using var input = new BufferedStream(response.ResponseStream, AgeFormat.ChunkSize);
            foreach (var piece in AgeFormat.Decrypt(input, password))
            {
                cancellationToken.ThrowIfCancellationRequested();
                output.Write(piece, 0, piece.Length);
            }
        }
        catch (Exception) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException("The download was cancelled", cancellationToken);
        }
        catch (Exception e) when (Explain(e) is not null)
        {
            throw new CloudBackupException(Explain(e)!, e);
        }
    }

    // The library signs each part with its SHA-256 and tries again after a short network failure.
    private async Task<PartETag> SendPartAsync(string name, string uploadId, int number, byte[] part, int length, CancellationToken cancellationToken)
    {
        using var stream = new MemoryStream(part, 0, length, writable: false);
        var response = await _client.UploadPartAsync(
            new UploadPartRequest
            {
                BucketName = _bucket,
                Key = name,
                UploadId = uploadId,
                PartNumber = number,
                PartSize = length,
                InputStream = stream,
                UseChunkEncoding = false,
            },
            cancellationToken).ConfigureAwait(false);
        return new PartETag(number, response.ETag);
    }

    private async Task TryAbortAsync(string name, string uploadId)
    {
        try
        {
            await _client.AbortMultipartUploadAsync(new AbortMultipartUploadRequest { BucketName = _bucket, Key = name, UploadId = uploadId })
                .ConfigureAwait(false);
        }
        catch (Exception e) when (e is AmazonClientException or AmazonServiceException or WebException or System.Net.Http.HttpRequestException)
        {
            // The first error matters more. A bucket rule can remove unfinished uploads.
        }
    }

    private string? Explain(Exception e) => e switch
    {
        AmazonS3Exception { ErrorCode: "NoSuchBucket" } => $"The bucket {_bucket} does not exist",
        AmazonS3Exception { ErrorCode: "NoSuchKey" } => "There is no backup with this name in the bucket",
        AmazonS3Exception { ErrorCode: "InvalidAccessKeyId" or "SignatureDoesNotMatch" } => "The access key or secret key is wrong",
        AmazonS3Exception { ErrorCode: "RequestTimeTooSkewed" } => "This computer's clock is wrong, so the storage service refused the request",
        AmazonS3Exception { StatusCode: HttpStatusCode.Forbidden } => $"This key is not allowed to do this in the bucket {_bucket}",
        AmazonS3Exception s3 => $"The storage service refused the request: {s3.Message}",
        AmazonClientException or AmazonServiceException or WebException or System.Net.Http.HttpRequestException =>
            $"Cannot reach the storage service: {e.Message}",
        _ => null,
    };
}

/// <summary>A cloud upload or download failed. The message explains why in plain words.</summary>
public sealed class CloudBackupException : Exception
{
    internal CloudBackupException(string message, Exception? inner = null) : base(message, inner)
    {
    }
}
