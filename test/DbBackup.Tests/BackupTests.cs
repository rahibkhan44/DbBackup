using System.Text;
using Microsoft.Data.SqlClient;
using Xunit;

namespace DbBackup.Tests;

[Collection(nameof(TestServer))]
public sealed class BackupTests(TestServer server) : IDisposable
{
    // Whatever happens in a test, nothing may be left behind.
    public void Dispose()
    {
        Assert.Equal(0, TestServer.TemporaryDatabases());
        Assert.Empty(TestServer.TemporaryFiles());
    }

    private static Task<TestResult> TestAsync(string path) => new BackupFile(path).TestAsync(TestServer.ConnectionString);

    private string CopyOf(string path, string name, Action<FileStream> change)
    {
        var copy = Path.Combine(server.Folder, name);
        File.Copy(path, copy);
        using var stream = new FileStream(copy, FileMode.Open, FileAccess.ReadWrite);
        change(stream);
        return copy;
    }

    // Changes one letter of a saved row, like a failing disk would.
    private static void DamageOneRow(FileStream stream)
    {
        var bytes = new byte[stream.Length];
        var read = 0;
        while (read < bytes.Length) read += stream.Read(bytes, read, bytes.Length - read);
        var position = Encoding.ASCII.GetString(bytes).IndexOf(TestServer.Marker, StringComparison.Ordinal);
        Assert.True(position > 0, "the row was not found in the backup");
        stream.Position = position;
        stream.WriteByte((byte)'X');
    }

    // A rebuild leaves the old page in the file too, so the first match may be a page that is no longer used.
    private static void DamageEveryCopyOfTheRow(FileStream stream)
    {
        var bytes = new byte[stream.Length];
        var read = 0;
        while (read < bytes.Length) read += stream.Read(bytes, read, bytes.Length - read);
        var text = Encoding.ASCII.GetString(bytes);
        var position = text.IndexOf(TestServer.Marker, StringComparison.Ordinal);
        Assert.True(position > 0, "the row was not found in the backup");
        for (; position > 0; position = text.IndexOf(TestServer.Marker, position + 1, StringComparison.Ordinal))
        {
            stream.Position = position;
            stream.WriteByte((byte)'X');
        }
    }

    [Fact]
    public async Task A_good_backup_works()
    {
        var before = DateTime.Now.AddSeconds(-2);
        var backup = await new SqlServerBackup(server.DatabaseConnection).BackupAsync(server.Folder);
        Assert.True(File.Exists(backup.Path));

        var result = await backup.TestAsync(TestServer.ConnectionString);

        Assert.True(result.Works, result + Environment.NewLine + result.Details);
        Assert.Null(result.Problem);
        Assert.Null(result.Warning);
        Assert.DoesNotContain("Warning", result.ToString());
        Assert.Null(result.LeftBehind);
        Assert.Equal(server.Database, result.Database);
        Assert.InRange(result.BackedUpAt!.Value, before, DateTime.Now.AddSeconds(2));
        Assert.Equal([("dbo.Empty", 0L), ("dbo.Orders", 500L)], result.Tables.Select(t => (t.Name, t.Rows)));
        Assert.Equal(500, TestServer.Scalar($"SELECT COUNT(*) FROM [{server.Database}].dbo.Orders"));
    }

    [Fact]
    public async Task Finds_damage_that_SQL_Servers_quick_check_misses()
    {
        var damaged = CopyOf(server.PlainBackup("plain.bak"), "damaged-row.bak", DamageOneRow);

        // The quick check says this file is fine. It throws if it finds a problem.
        TestServer.Run($"RESTORE VERIFYONLY FROM DISK = '{damaged}'");

        var result = await TestAsync(damaged);
        Assert.Equal(TestStatus.Broken, result.Status);
        Assert.Contains("data inside is damaged", result.Problem);
        Assert.NotNull(result.Details);
        Assert.Empty(result.Tables);
    }

    [Fact]
    public async Task Finds_damage_in_our_own_backups()
    {
        var backup = await new SqlServerBackup(server.DatabaseConnection).BackupAsync(server.Folder);
        var result = await TestAsync(CopyOf(backup.Path, "damaged-own.bak", DamageOneRow));
        Assert.Equal(TestStatus.Broken, result.Status);
        Assert.Contains("damaged or incomplete", result.Problem);
    }

    // A database whose rows were written with this setting. Returns the path of a backup without checksums.
    private string BackupOfDatabaseWith(string pageVerify, string beforeBackup = "")
    {
        var name = "PageVerify" + Guid.NewGuid().ToString("N");
        var path = Path.Combine(server.Folder, name + ".bak");
        try
        {
            TestServer.Run($"CREATE DATABASE {name} ON (NAME = 'data', FILENAME = '{server.Folder}\\{name}.mdf') LOG ON (NAME = 'log', FILENAME = '{server.Folder}\\{name}.ldf')");
            TestServer.Run($"ALTER DATABASE {name} SET PAGE_VERIFY {pageVerify}");
            TestServer.Run($"USE {name}; CREATE TABLE dbo.Orders (Id int PRIMARY KEY, Note char(50)); INSERT dbo.Orders VALUES (1, '{TestServer.Marker}'); CHECKPOINT");
            if (beforeBackup.Length > 0) TestServer.Run($"USE {name}; {beforeBackup}");
            TestServer.Run($"BACKUP DATABASE {name} TO DISK = '{path}' WITH NO_CHECKSUM");
        }
        finally
        {
            TestServer.Run($"IF DB_ID('{name}') IS NOT NULL DROP DATABASE {name}");
        }

        return path;
    }

    [Theory]
    [InlineData("NONE")]
    [InlineData("TORN_PAGE_DETECTION")]
    public async Task Warns_when_the_database_does_not_use_page_checksums(string setting)
    {
        var result = await TestAsync(BackupOfDatabaseWith(setting));
        Assert.True(result.Works, result + Environment.NewLine + result.Details);
        Assert.Contains($"PAGE_VERIFY is {setting}", result.Warning);
        Assert.Contains("Warning: ", result.ToString());
    }

    [Fact]
    public async Task Damage_without_page_checksums_is_not_found_but_there_is_a_warning()
    {
        var result = await TestAsync(CopyOf(BackupOfDatabaseWith("NONE"), "damaged-none.bak", DamageOneRow));
        Assert.True(result.Works, result + Environment.NewLine + result.Details);
        Assert.NotNull(result.Warning);
    }

    // The README explains this limit: a page gets its checksum only when it is written again.
    [Theory]
    [InlineData("", TestStatus.Works)]
    [InlineData("ALTER INDEX ALL ON dbo.Orders REBUILD;", TestStatus.Broken)]
    public async Task Switching_checksums_on_protects_old_rows_only_after_a_rebuild(string rebuild, TestStatus expected)
    {
        var path = BackupOfDatabaseWith("NONE", $"ALTER DATABASE CURRENT SET PAGE_VERIFY CHECKSUM; {rebuild} CHECKPOINT");
        var result = await TestAsync(CopyOf(path, $"damaged-switched-{expected}.bak", DamageEveryCopyOfTheRow));
        Assert.True(result.Status == expected, result + Environment.NewLine + result.Details);
        Assert.Null(result.Warning);
    }

    [Theory]
    [InlineData(10)]
    [InlineData(50)]
    [InlineData(95)]
    public async Task A_half_copied_file_is_broken(int percent)
    {
        var cut = CopyOf(server.PlainBackup($"whole{percent}.bak"), $"cut{percent}.bak", s => s.SetLength(s.Length * percent / 100));
        var result = await TestAsync(cut);
        Assert.True(result.Status == TestStatus.Broken, result + Environment.NewLine + result.Details);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(5)]
    [InlineData(5_000_000)]
    public async Task A_file_that_is_not_a_backup_is_broken(int length)
    {
        var path = Path.Combine(server.Folder, $"text{length}.bak");
        File.WriteAllText(path, new string('x', length));
        var result = await TestAsync(path);
        Assert.True(result.Status == TestStatus.Broken, result + Environment.NewLine + result.Details);
    }

    [Fact]
    public async Task A_missing_file_is_not_called_broken()
    {
        var result = await TestAsync(Path.Combine(server.Folder, "it's not here.bak"));
        Assert.Equal(TestStatus.NotTested, result.Status);
        Assert.Contains("cannot open", result.Problem);
    }

    [Fact]
    public async Task An_unreachable_test_server_is_not_called_broken()
    {
        var path = server.PlainBackup("unreachable.bak");
        var result = await new BackupFile(path).TestAsync(@"Server=(localdb)\DbBackupDoesNotExist;Integrated Security=true;Connect Timeout=5");
        Assert.Equal(TestStatus.NotTested, result.Status);
        Assert.Contains("Cannot connect to the test server", result.Problem);
        Assert.NotNull(result.Details);
    }

    // Dividing by zero says nothing about a backup, and DbBackup has no text for it.
    [Fact]
    public void An_unknown_error_is_not_called_broken()
    {
        var error = Assert.Throws<SqlException>(() => TestServer.Run("SELECT 1 / 0"));
        var (status, problem) = SqlProblem.WhenTesting(error, "Shop.bak");
        Assert.Equal(TestStatus.NotTested, status);
        Assert.Equal($"The test failed: {error.Message}", problem);
        Assert.Equal($"The backup failed: {error.Message}", SqlProblem.WhenBackingUp(error, "Shop", "D:\\"));
        Assert.Equal($"8134: {error.Message}", SqlProblem.Details(error));
    }

    [Fact]
    public async Task Tests_the_newest_full_backup_when_a_file_holds_several()
    {
        var path = server.PlainBackup("several.bak");
        TestServer.Run($"INSERT [{server.Database}].dbo.Empty VALUES (1)");
        try
        {
            server.PlainBackup("several.bak", "NOINIT");
        }
        finally
        {
            TestServer.Run($"DELETE [{server.Database}].dbo.Empty");
        }

        Assert.Equal(1, (await TestAsync(path)).Tables.Single(t => t.Name == "dbo.Empty").Rows);
    }

    [Fact]
    public async Task A_differential_backup_alone_is_not_tested()
    {
        server.PlainBackup("base.bak");
        var result = await TestAsync(server.PlainBackup("differential.bak", "DIFFERENTIAL"));
        Assert.Equal(TestStatus.NotTested, result.Status);
        Assert.Contains("no full backup", result.Problem);
    }

    [Fact]
    public async Task Our_backup_does_not_disturb_other_backup_jobs()
    {
        server.PlainBackup("nightly.bak");
        await new SqlServerBackup(server.DatabaseConnection).BackupAsync(server.Folder);
        var differential = server.PlainBackup("next-day.bak", "DIFFERENTIAL");

        // The differential must still belong to the nightly backup, not to ours.
        var name = "RestoreChain" + Guid.NewGuid().ToString("N");
        string Move(string file) => $"MOVE 'it''s data' TO '{server.Folder}\\{file}.mdf', MOVE 'log' TO '{server.Folder}\\{file}.ldf'";
        try
        {
            TestServer.Run($"RESTORE DATABASE {name} FROM DISK = '{server.Folder}\\nightly.bak' WITH NORECOVERY, {Move("chain")}");
            TestServer.Run($"RESTORE DATABASE {name} FROM DISK = '{differential}' WITH RECOVERY");
        }
        finally
        {
            TestServer.Run($"IF DB_ID('{name}') IS NOT NULL DROP DATABASE {name}");
        }
    }

    [Fact]
    public async Task A_cancelled_test_still_cleans_up()
    {
        var path = server.PlainBackup("cancelled.bak");
        foreach (var milliseconds in new[] { 0, 30, 100, 200, 400 })
        {
            using var cancel = new CancellationTokenSource(milliseconds);
            try
            {
                await new BackupFile(path).TestAsync(TestServer.ConnectionString, cancel.Token);
            }
            catch (OperationCanceledException)
            {
                // Stopping early is what we asked for.
            }

            Assert.Equal(0, TestServer.TemporaryDatabases());
            Assert.Empty(TestServer.TemporaryFiles());
        }
    }

    [Fact]
    public async Task A_folder_that_does_not_exist_gives_a_clear_error()
    {
        var error = await Assert.ThrowsAsync<BackupFailedException>(
            () => new SqlServerBackup(server.DatabaseConnection).BackupAsync(Path.Combine(server.Folder, "missing")));
        Assert.Contains("cannot write to", error.Message);
    }

    [Fact]
    public async Task Deletes_old_files_from_the_folder()
    {
        var folder = Directory.CreateDirectory(Path.Combine(server.Folder, "old")).FullName;
        var database = new SqlServerBackup(server.DatabaseConnection);
        var current = await database.BackupAsync(folder);
        var old = Path.Combine(folder, OldBackups.FileName(server.Database, DateTime.Now.AddDays(-30)));
        File.WriteAllText(old, "old");
        File.WriteAllText(Path.Combine(folder, "accounts.xlsx"), "not ours");
        Assert.Empty(database.DeleteOld(folder, keepDays: 7, keepAtLeast: 2));
        Assert.Equal([Path.GetFileName(old)], database.DeleteOld(folder, keepDays: 7, keepAtLeast: 1));
        Assert.True(File.Exists(current.Path));
        Assert.Equal(2, Directory.GetFiles(folder).Length);

        var newer = await database.BackupAsync(folder);
        Assert.Equal([Path.GetFileName(current.Path)], database.KeepNewest(folder, 1));
        Assert.True(File.Exists(newer.Path));
    }

    [Theory]
    [InlineData(TestServer.ConnectionString + ";Database=NoSuchShop", "cannot open the database NoSuchShop")]
    [InlineData(@"Server=(localdb)\DbBackupDoesNotExist;Integrated Security=true;Connect Timeout=5;Database=Shop", "Cannot connect to SQL Server")]
    [InlineData("Server=127.0.0.1,1;User ID=x;Password=x;Connect Timeout=5;Database=Shop", "Cannot connect to SQL Server")]
    public async Task A_wrong_connection_gives_a_clear_error(string connectionString, string expected)
    {
        var error = await Assert.ThrowsAsync<BackupFailedException>(() => new SqlServerBackup(connectionString).BackupAsync(server.Folder));
        Assert.Contains(expected, error.Message);
    }

    [Fact]
    public async Task Finds_the_newest_file()
    {
        var folder = Directory.CreateDirectory(Path.Combine(server.Folder, "newest")).FullName;
        Assert.Null(BackupFile.NewestIn(folder));
        var database = new SqlServerBackup(server.DatabaseConnection);
        await database.BackupAsync(folder);
        var second = await database.BackupAsync(folder);
        File.WriteAllText(Path.Combine(folder, "notes.txt"), "newer, but not a backup");
        Assert.Equal(second.Path, BackupFile.NewestIn(folder)!.Path);
    }
}

public class PathTests
{
    private static readonly DateTime Time = new(2027, 1, 31, 14, 5, 9, 7);

    [Theory]
    [InlineData(@"D:\Backups", @"D:\Backups\Shop_20270131_140509_007.bak")]
    [InlineData(@"D:\Backups\", @"D:\Backups\Shop_20270131_140509_007.bak")]
    [InlineData("D:/Backups", @"D:\Backups\Shop_20270131_140509_007.bak")]
    [InlineData(@"D:\", @"D:\Shop_20270131_140509_007.bak")]
    [InlineData(@"\\nas\backups", @"\\nas\backups\Shop_20270131_140509_007.bak")]
    [InlineData("/var/backups", "/var/backups/Shop_20270131_140509_007.bak")]
    public void Builds_the_file_path(string folder, string expected) =>
        Assert.Equal(expected, SqlServerBackup.FilePath(folder, "Shop", Time));

    [Fact]
    public void Removes_letters_that_files_cannot_have() =>
        Assert.Equal(@"D:\a_b_c_20270131_140509_007.bak", SqlServerBackup.FilePath(@"D:\", "a/b:c", Time));

    [Theory]
    [InlineData("")]
    [InlineData("Backups")]
    [InlineData(@"..\Backups")]
    [InlineData(@"\Backups")]
    [InlineData("D:Backups")]
    public void Refuses_a_path_that_is_not_full(string folder) =>
        Assert.Throws<ArgumentException>(() => SqlServerBackup.FilePath(folder, "Shop", Time));

    [Theory]
    [InlineData("Server=x")]
    [InlineData("Server=x;Database=master")]
    [InlineData("Server=x;Database=TempDb")]
    [InlineData("Server=x;Database=model")]
    [InlineData("Server=x;Database=msdb")]
    public void Refuses_a_missing_or_system_database(string connectionString) =>
        Assert.Throws<ArgumentException>(() => new SqlServerBackup(connectionString));
}
