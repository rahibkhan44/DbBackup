using System.Diagnostics;
using Microsoft.Data.SqlClient;

namespace DbBackup;

/// <summary>A backup file made by DbBackup or by any other SQL Server tool.</summary>
public sealed class BackupFile
{
    /// <summary>Every temporary database starts with this.</summary>
    public const string TemporaryPrefix = "DbBackupTest_";

    private const string EncryptedEnding = ".age";

    /// <summary>Uses a backup you already have.</summary>
    /// <param name="path">Full path to the file.</param>
    public BackupFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("A path is required", nameof(path));
        Path = path;
    }

    /// <summary>Full path to the file, as the SQL Server that made it sees it.</summary>
    public string Path { get; }

    /// <summary>Finds the newest backup in a folder, or null if there is none.</summary>
    /// <param name="folder">The folder to look in. Subfolders are not searched.</param>
    /// <param name="pattern">Which files count, such as <c>Shop_*.bak</c>.</param>
    public static BackupFile? NewestIn(string folder, string pattern = "*.bak")
    {
        var newest = new DirectoryInfo(folder).EnumerateFiles(pattern).OrderByDescending(f => f.LastWriteTimeUtc).FirstOrDefault();
        return newest is null ? null : new BackupFile(newest.FullName);
    }

    /// <summary>
    /// Restores the backup into a temporary database, checks it for damage, counts the rows and deletes it again.
    /// A bad backup returns a result and does not throw. Existing databases are never replaced.
    /// </summary>
    /// <param name="testServer">
    /// Connection string of the SQL Server to restore on. Use a separate one, such as LocalDB, not your live server.
    /// It must be able to read the file, and it cannot be older than the server that made the backup.
    /// </param>
    /// <param name="cancellationToken">Stops the test. A restore that has started is finished first, so that the temporary database can be deleted.</param>
    public async Task<TestResult> TestAsync(string testServer, CancellationToken cancellationToken = default)
    {
        var connectionString = new SqlConnectionStringBuilder(testServer)
        {
            InitialCatalog = "master",
            // A pooled connection could keep the temporary database in use.
            Pooling = false,
        }.ConnectionString;

        var timer = Stopwatch.StartNew();
        var result = new TestResult();
        var name = TemporaryPrefix + Guid.NewGuid().ToString("N");
        var restoreStarted = false;
        try
        {
            using var connection = new SqlConnection(connectionString);
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

            if (await ReadHeaderAsync(connection, result, cancellationToken).ConfigureAwait(false) is { } backup)
            {
                var restore = await RestoreCommandAsync(connection, name, backup, cancellationToken).ConfigureAwait(false);
                restoreStarted = true;

                // Not cancelled on purpose. SQL Server can leave files behind when a restore is interrupted.
                await Sql.RunAsync(connection, restore, CancellationToken.None).ConfigureAwait(false);
                await Sql.RunAsync(connection, $"DBCC CHECKDB ({Sql.Text(name)}) WITH NO_INFOMSGS, ALL_ERRORMSGS", cancellationToken).ConfigureAwait(false);
                result.Tables = await CountRowsAsync(connection, name, cancellationToken).ConfigureAwait(false);
                result.Warning = await PageChecksumWarningAsync(connection, name, cancellationToken).ConfigureAwait(false);
                result.Status = TestStatus.Works;
            }
        }
        catch (SqlException e) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException("The test was cancelled", e, cancellationToken);
        }
        catch (SqlException e)
        {
            (result.Status, result.Problem) = SqlProblem.WhenTesting(e, Path);
            result.Details = SqlProblem.Details(e);
        }
        finally
        {
            if (restoreStarted && !await TryDropAsync(connectionString, name).ConfigureAwait(false)) result.LeftBehind = name;
        }

        result.Took = timer.Elapsed;
        return result;
    }

    /// <summary>
    /// Encrypts the backup on this computer and uploads it. The file appears in the cloud only when all of it has arrived.
    /// Test the backup first, so that you never store a broken one.
    /// </summary>
    /// <param name="storage">Your storage.</param>
    /// <param name="password">
    /// Locks the file. Nobody can open the backup without it, so keep a copy of the password away from this computer.
    /// </param>
    /// <param name="cancellationToken">Stops the upload.</param>
    /// <returns>The name of the file in the cloud.</returns>
    /// <exception cref="CloudBackupException">The upload failed.</exception>
    public async Task<string> UploadAsync(CloudStorage storage, string password, CancellationToken cancellationToken = default)
    {
        if (storage is null) throw new ArgumentNullException(nameof(storage));
        if (string.IsNullOrEmpty(password)) throw new ArgumentException("A password is required", nameof(password));

        var name = System.IO.Path.GetFileName(Path) + EncryptedEnding;

        // Encryption is heavy work, so keep it off the window of a desktop app.
        await Task.Run(async () =>
        {
            using var file = new FileStream(Path, FileMode.Open, FileAccess.Read, FileShare.Read);
            var pieces = AgeFormat.Encrypt(file, password, out var size);
            await storage.UploadAsync(name, pieces, size, cancellationToken).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
        return name;
    }

    /// <summary>Downloads a backup and opens it with its password. An existing file is never replaced.</summary>
    /// <param name="storage">Your storage.</param>
    /// <param name="name">The name that <see cref="UploadAsync"/> returned.</param>
    /// <param name="password">The password it was uploaded with.</param>
    /// <param name="folder">Where to save the file on this computer.</param>
    /// <param name="cancellationToken">Stops the download.</param>
    /// <exception cref="CloudBackupException">The download failed, the password is wrong or the file is damaged.</exception>
    public static async Task<BackupFile> DownloadAsync(
        CloudStorage storage, string name, string password, string folder, CancellationToken cancellationToken = default)
    {
        if (storage is null) throw new ArgumentNullException(nameof(storage));
        if (string.IsNullOrEmpty(password)) throw new ArgumentException("A password is required", nameof(password));

        var fileName = System.IO.Path.GetFileName(name);
        if (fileName.EndsWith(EncryptedEnding, StringComparison.Ordinal)) fileName = fileName.Substring(0, fileName.Length - EncryptedEnding.Length);
        if (fileName.Length == 0) throw new ArgumentException("A file name is required", nameof(name));
        var path = System.IO.Path.Combine(System.IO.Path.GetFullPath(folder), fileName);
        if (File.Exists(path)) throw new IOException($"{path} already exists");

        // Use another name until the whole file has been checked, so a half download is never taken for a backup.
        var unfinished = $"{path}.{Guid.NewGuid():N}.partial";
        try
        {
            await Task.Run(async () =>
            {
                using var file = new FileStream(unfinished, FileMode.CreateNew);
                await storage.DownloadAsync(name, password, file, cancellationToken).ConfigureAwait(false);
            }, cancellationToken).ConfigureAwait(false);
            File.Move(unfinished, path);
        }
        finally
        {
            File.Delete(unfinished);
        }

        return new BackupFile(path);
    }

    // One file can hold several backups. Only the newest full one is tested.
    private async Task<(int Position, bool HasChecksums)?> ReadHeaderAsync(SqlConnection connection, TestResult result, CancellationToken cancellationToken)
    {
        const byte Full = 1;
        (int Position, bool HasChecksums)? newest = null;
        using var command = Sql.Command(connection, $"RESTORE HEADERONLY FROM DISK = {Sql.Text(Path)}");
        using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            // SQL Server lists a half-written backup, but leaves its details empty.
            if (reader["BackupType"] is DBNull)
            {
                result.Status = TestStatus.Broken;
                result.Problem = SqlProblem.Incomplete;
                return null;
            }

            if (Convert.ToByte(reader["BackupType"], null) != Full) continue;
            newest = (Convert.ToInt32(reader["Position"], null), Convert.ToBoolean(reader["HasBackupChecksums"], null));
            result.Database = reader["DatabaseName"] as string;
            result.BackedUpAt = reader["BackupFinishDate"] as DateTime?;
        }

        if (newest is null) result.Problem = "This file has no full backup in it. Differential and log backups cannot be tested alone";
        return newest;
    }

    private async Task<string> RestoreCommandAsync(
        SqlConnection connection, string name, (int Position, bool HasChecksums) backup, CancellationToken cancellationToken)
    {
        string folder;
        using (var command = Sql.Command(connection, "SELECT CONVERT(nvarchar(4000), SERVERPROPERTY('InstanceDefaultDataPath'))"))
        {
            folder = (string)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
        }

        // Give every file a new name, so the restore can never touch the files of a real database.
        var moves = new List<string>();
        using (var command = Sql.Command(connection, $"RESTORE FILELISTONLY FROM DISK = {Sql.Text(Path)} WITH FILE = {backup.Position}"))
        using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var logicalName = (string)reader["LogicalName"];
                moves.Add($"MOVE {Sql.Text(logicalName)} TO {Sql.Text($"{folder}{name}_{moves.Count}.tmp")}");
            }
        }

        var checksum = backup.HasChecksums ? ", CHECKSUM" : "";
        return $"RESTORE DATABASE {Sql.Name(name)} FROM DISK = {Sql.Text(Path)} WITH FILE = {backup.Position}{checksum}, {string.Join(", ", moves)}";
    }

    private static async Task<List<TableRows>> CountRowsAsync(SqlConnection connection, string name, CancellationToken cancellationToken)
    {
        var database = Sql.Name(name);
        var tables = new List<TableRows>();
        using var command = Sql.Command(connection, $"""
            SELECT s.name, t.name, SUM(p.rows)
            FROM {database}.sys.tables t
            JOIN {database}.sys.schemas s ON s.schema_id = t.schema_id
            JOIN {database}.sys.partitions p ON p.object_id = t.object_id AND p.index_id IN (0, 1)
            WHERE t.is_ms_shipped = 0
            GROUP BY s.name, t.name
            ORDER BY s.name, t.name
            """);
        using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            tables.Add(new TableRows($"{reader.GetString(0)}.{reader.GetString(1)}", reader.GetInt64(2)));
        }

        return tables;
    }

    // Without page checksums, CHECKDB sees a changed letter or number as normal data. The copy keeps the setting of the real database.
    private static async Task<string?> PageChecksumWarningAsync(SqlConnection connection, string name, CancellationToken cancellationToken)
    {
        using var command = Sql.Command(connection, $"SELECT page_verify_option_desc FROM sys.databases WHERE name = {Sql.Text(name)}");
        var setting = (string)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
        return setting == "CHECKSUM"
            ? null
            : $"This database does not use page checksums (PAGE_VERIFY is {setting}), so changed values may not be noticed. Set PAGE_VERIFY to CHECKSUM, then rebuild the indexes";
    }

    // Uses a new connection, because the first one may be broken or cancelled.
    private static async Task<bool> TryDropAsync(string connectionString, string name)
    {
        try
        {
            using var connection = new SqlConnection(connectionString);
            await connection.OpenAsync().ConfigureAwait(false);
            await Sql.RunAsync(connection, $"IF DB_ID({Sql.Text(name)}) IS NOT NULL DROP DATABASE {Sql.Name(name)}", CancellationToken.None)
                .ConfigureAwait(false);
            return true;
        }
        catch (SqlException)
        {
            return false;
        }
    }
}
