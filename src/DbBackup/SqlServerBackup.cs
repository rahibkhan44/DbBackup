using Microsoft.Data.SqlClient;

namespace DbBackup;

/// <summary>Backs up one SQL Server database.</summary>
public sealed class SqlServerBackup
{
    private readonly string _connectionString;

    /// <summary>Chooses the database to back up.</summary>
    /// <param name="connectionString">A normal connection string. It must include the database name.</param>
    public SqlServerBackup(string connectionString)
    {
        var builder = new SqlConnectionStringBuilder(connectionString);
        if (string.IsNullOrWhiteSpace(builder.InitialCatalog))
        {
            throw new ArgumentException("The connection string must include a database name", nameof(connectionString));
        }

        Database = builder.InitialCatalog;
        if (Database.ToUpperInvariant() is "MASTER" or "MODEL" or "MSDB" or "TEMPDB")
        {
            throw new ArgumentException($"{Database} is a system database. DbBackup only handles your own databases", nameof(connectionString));
        }

        _connectionString = connectionString;
    }

    /// <summary>The database that will be backed up.</summary>
    public string Database { get; }

    /// <summary>
    /// Makes a full backup in a new file and never replaces an older one.
    /// It does not disturb other backup jobs on the same database.
    /// </summary>
    /// <param name="folder">
    /// A full path, such as <c>D:\Backups</c> or <c>\\nas\backups</c>. SQL Server writes the file itself,
    /// so this must be a folder that the SQL Server computer can reach.
    /// </param>
    /// <param name="cancellationToken">Stops the backup. An unfinished file may stay in the folder.</param>
    /// <exception cref="BackupFailedException">The backup could not be made.</exception>
    public async Task<BackupFile> BackupAsync(string folder, CancellationToken cancellationToken = default)
    {
        var path = FilePath(folder, Database, DateTime.Now);
        try
        {
            using var connection = new SqlConnection(_connectionString);
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            using var command = connection.CreateCommand();

            // CHECKSUM makes SQL Server stop if a page is already damaged, instead of saving the damage.
            command.CommandText = "BACKUP DATABASE @database TO DISK = @path WITH COPY_ONLY, CHECKSUM";
            command.CommandTimeout = 0;
            command.Parameters.AddWithValue("@database", Database);
            command.Parameters.AddWithValue("@path", path);
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (SqlException e) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException("The backup was cancelled", e, cancellationToken);
        }
        catch (SqlException e)
        {
            throw new BackupFailedException(SqlProblem.WhenBackingUp(e, Database, folder), e);
        }

        return new BackupFile(path);
    }

    /// <summary>
    /// Deletes old backups of this database from a folder. Only files that DbBackup made and named are deleted.
    /// Call it after a new backup has passed its test.
    /// </summary>
    /// <param name="folder">The folder, as this computer sees it.</param>
    /// <param name="keepDays">Backups younger than this stay.</param>
    /// <param name="keepAtLeast">This many of the newest backups always stay, whatever their age.</param>
    /// <returns>The names of the deleted files.</returns>
    public IReadOnlyList<string> DeleteOld(string folder, int keepDays, int keepAtLeast = 3) =>
        Delete(folder, names => OldBackups.Choose(names, Database, keepDays, keepAtLeast, DateTime.Now));

    /// <summary>
    /// Keeps the newest backups of this database in a folder and deletes the rest, whatever their age.
    /// Only files that DbBackup made and named are deleted. Call it after a new backup has passed its test.
    /// </summary>
    /// <param name="folder">The folder, as this computer sees it.</param>
    /// <param name="count">How many backups stay.</param>
    /// <returns>The names of the deleted files.</returns>
    public IReadOnlyList<string> KeepNewest(string folder, int count) =>
        Delete(folder, names => OldBackups.AllButNewest(names, Database, count));

    private static List<string> Delete(string folder, Func<IEnumerable<string>, List<string>> choose)
    {
        var files = new DirectoryInfo(folder).GetFiles().ToDictionary(f => f.Name);
        var old = choose(files.Keys);
        foreach (var name in old) files[name].Delete();
        return old;
    }

    internal static string FilePath(string folder, string database, DateTime now)
    {
        if (string.IsNullOrWhiteSpace(folder)) throw new ArgumentException("A folder is required", nameof(folder));

        // The path belongs to the SQL Server computer, which can be Linux while this one is Windows.
        var linux = folder[0] == '/';
        var separator = linux ? '/' : '\\';
        var fullFolder = (linux ? folder : folder.Replace('/', '\\')).TrimEnd(separator);
        var isFull = linux || fullFolder.StartsWith(@"\\", StringComparison.Ordinal)
            || (folder.Length > 2 && folder[1] == ':' && folder[2] is '\\' or '/');
        if (!isFull) throw new ArgumentException($"Use a full path, such as D:\\Backups. This is not one: {folder}", nameof(folder));

        return $"{fullFolder}{separator}{OldBackups.FileName(database, now)}";
    }
}

/// <summary>The backup could not be made. The message explains why in plain words.</summary>
public sealed class BackupFailedException : Exception
{
    internal BackupFailedException(string message, Exception inner) : base(message, inner)
    {
    }
}
