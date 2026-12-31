using System.Diagnostics;
using Microsoft.Data.SqlClient;
using Xunit;

namespace DbBackup.Tests;

/// <summary>
/// A LocalDB instance that is used for nothing else. The name is fixed on purpose:
/// these tests create and delete databases, so they must never run on another server.
/// </summary>
public sealed class TestServer : IDisposable
{
    private const string Instance = "DbBackupTest";
    public const string ConnectionString = $@"Server=(localdb)\{Instance};Integrated Security=true;Connect Timeout=60";
    public const string Marker = "FIND-THIS-ROW";

    public TestServer()
    {
        // Does nothing if the instance already exists.
        using var process = Process.Start(new ProcessStartInfo("sqllocaldb", $"create {Instance}") { UseShellExecute = false, CreateNoWindow = true })!;
        process.WaitForExit();

        Directory.CreateDirectory(Folder);
        Run($"CREATE DATABASE [{Database}] ON (NAME = 'it''s data', FILENAME = '{Folder}\\source.mdf') LOG ON (NAME = 'log', FILENAME = '{Folder}\\source.ldf')");
        Run($"""
            USE [{Database}];
            CREATE TABLE dbo.Orders (Id int PRIMARY KEY, Note char(2000) NOT NULL);
            INSERT dbo.Orders SELECT n, CONCAT('{Marker}-', n) FROM (SELECT TOP (500) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_columns) numbers;
            CREATE TABLE dbo.Empty (Id int);
            """);
    }

    public string Database { get; } = "Shop's " + Guid.NewGuid().ToString("N");

    public string Folder { get; } = Path.Combine(Path.GetTempPath(), "dbbackup-" + Guid.NewGuid().ToString("N"));

    public string DatabaseConnection => $"{ConnectionString};Database=\"{Database}\";Pooling=false";

    public void Dispose()
    {
        Run($"DROP DATABASE [{Database}]");
        Directory.Delete(Folder, recursive: true);
    }

    /// <summary>A backup made the way many people make it: without checksums.</summary>
    public string PlainBackup(string name, string options = "NO_CHECKSUM")
    {
        var path = Path.Combine(Folder, name);
        Run($"BACKUP DATABASE [{Database}] TO DISK = '{path}' WITH {options}");
        return path;
    }

    public static void Run(string sql) => Scalar(sql);

    public static object? Scalar(string sql)
    {
        using var connection = new SqlConnection(ConnectionString + ";Pooling=false");
        connection.Open();
        using var command = new SqlCommand(sql, connection) { CommandTimeout = 120 };
        return command.ExecuteScalar();
    }

    public static int TemporaryDatabases() => (int)Scalar($"SELECT COUNT(*) FROM sys.databases WHERE name LIKE '{BackupFile.TemporaryPrefix}%'")!;

    public static string[] TemporaryFiles() =>
        Directory.GetFiles((string)Scalar("SELECT CONVERT(nvarchar(4000), SERVERPROPERTY('InstanceDefaultDataPath'))")!, BackupFile.TemporaryPrefix + "*");
}

[CollectionDefinition(nameof(TestServer))]
public class TestServerCollection : ICollectionFixture<TestServer>;
