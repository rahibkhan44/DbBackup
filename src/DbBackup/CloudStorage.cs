namespace DbBackup;

/// <summary>
/// A place in the cloud for encrypted backups. Use <see cref="S3Storage"/>, <see cref="AzureStorage"/>,
/// <see cref="GoogleDriveStorage"/> or <see cref="OneDriveStorage"/>. Create one and use it for all your backups.
/// </summary>
public abstract class CloudStorage : IDisposable
{
    private protected CloudStorage()
    {
    }

    /// <summary>
    /// Deletes old backups of one database. Only files that DbBackup made and named are deleted.
    /// Call it after a new backup has been uploaded.
    /// </summary>
    /// <param name="database">The database name.</param>
    /// <param name="keepDays">Backups younger than this stay.</param>
    /// <param name="keepAtLeast">This many of the newest backups always stay, whatever their age.</param>
    /// <param name="cancellationToken">Stops the work.</param>
    /// <returns>The names of the deleted files.</returns>
    /// <exception cref="CloudBackupException">The storage service refused or could not be reached.</exception>
    public Task<IReadOnlyList<string>> DeleteOldAsync(
        string database, int keepDays, int keepAtLeast = 3, CancellationToken cancellationToken = default) =>
        DeleteAsync(database, names => OldBackups.Choose(names, database, keepDays, keepAtLeast, DateTime.Now), cancellationToken);

    /// <summary>
    /// Keeps the newest backups of one database and deletes the rest, whatever their age.
    /// Only files that DbBackup made and named are deleted. Call it after a new backup has been uploaded.
    /// </summary>
    /// <param name="database">The database name.</param>
    /// <param name="count">How many backups stay.</param>
    /// <param name="cancellationToken">Stops the work.</param>
    /// <returns>The names of the deleted files.</returns>
    /// <exception cref="CloudBackupException">The storage service refused or could not be reached.</exception>
    public Task<IReadOnlyList<string>> KeepNewestAsync(string database, int count, CancellationToken cancellationToken = default) =>
        DeleteAsync(database, names => OldBackups.AllButNewest(names, database, count), cancellationToken);

    private async Task<IReadOnlyList<string>> DeleteAsync(
        string database, Func<IEnumerable<string>, List<string>> choose, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(database)) throw new ArgumentException("A database name is required", nameof(database));
        var files = await ListAsync(OldBackups.SafeName(database) + "_", cancellationToken).ConfigureAwait(false);
        var old = choose(files.Select(f => f.Name));
        foreach (var file in files.Where(f => old.Contains(f.Name))) await DeleteAsync(file, cancellationToken).ConfigureAwait(false);
        return old;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    /// <summary>Closes the connections.</summary>
    /// <param name="disposing">Always true.</param>
    protected abstract void Dispose(bool disposing);

    internal abstract Task UploadAsync(string name, IEnumerable<byte[]> pieces, long totalSize, CancellationToken cancellationToken);

    internal abstract Task<Stream> OpenAsync(string name, CancellationToken cancellationToken);

    /// <summary>Lists files. It may return some whose names do not start with the prefix.</summary>
    private protected abstract Task<List<CloudFile>> ListAsync(string prefix, CancellationToken cancellationToken);

    private protected abstract Task DeleteAsync(CloudFile file, CancellationToken cancellationToken);

    internal async Task DownloadAsync(string name, string password, Stream output, CancellationToken cancellationToken)
    {
        try
        {
            using var stream = await OpenAsync(name, cancellationToken).ConfigureAwait(false);
            using var stop = cancellationToken.Register(stream.Dispose);
            using var input = new BufferedStream(stream, AgeFormat.ChunkSize);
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
    }

    /// <summary>Collects small pieces into parts of one size. The same memory is used again for every part.</summary>
    private protected static IEnumerable<ArraySegment<byte>> Parts(IEnumerable<byte[]> pieces, int size)
    {
        var part = new byte[size];
        var used = 0;
        foreach (var piece in pieces)
        {
            for (var taken = 0; taken < piece.Length;)
            {
                var count = Math.Min(piece.Length - taken, size - used);
                Buffer.BlockCopy(piece, taken, part, used, count);
                taken += count;
                used += count;
                if (used < size) continue;
                yield return new ArraySegment<byte>(part, 0, used);
                used = 0;
            }
        }

        if (used > 0) yield return new ArraySegment<byte>(part, 0, used);
    }

    /// <summary>A part size that needs no more than the allowed number of parts.</summary>
    internal static int PartSize(long totalSize, int smallest, int mostParts) =>
        (int)Math.Max(smallest, (totalSize + mostParts - 1) / mostParts);
}

internal sealed class CloudFile(string name, string id)
{
    public string Name { get; } = name;

    public string Id { get; } = id;
}

/// <summary>A cloud upload, download or sign-in failed. The message explains why in plain words.</summary>
public sealed class CloudBackupException : Exception
{
    internal CloudBackupException(string message, Exception? inner = null) : base(message, inner)
    {
    }
}
