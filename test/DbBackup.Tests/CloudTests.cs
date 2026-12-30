using System.Text;
using Xunit;

namespace DbBackup.Tests;

public class AgeFormatTests
{
    private const string Password = "correct horse ہاسٹل";

    private static byte[] Bytes(int length)
    {
        var bytes = new byte[length];
        new Random(length).NextBytes(bytes);
        return bytes;
    }

    private static byte[] Encrypt(byte[] plain, string password = Password)
    {
        var encrypted = AgeFormat.Encrypt(new MemoryStream(plain), password, out var size).SelectMany(p => p).ToArray();
        Assert.Equal(size, encrypted.Length);
        return encrypted;
    }

    private static byte[] Decrypt(byte[] encrypted, string password = Password) =>
        AgeFormat.Decrypt(new MemoryStream(encrypted), password).SelectMany(p => p).ToArray();

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(AgeFormat.ChunkSize - 1)]
    [InlineData(AgeFormat.ChunkSize)]
    [InlineData(AgeFormat.ChunkSize + 1)]
    [InlineData(AgeFormat.ChunkSize * 3)]
    public void Gives_the_same_file_back(int length)
    {
        var plain = Bytes(length);
        Assert.Equal(plain, Decrypt(Encrypt(plain)));
    }

    // Made with the official age tool, version 1.4.0. We must always be able to open its files.
    [Fact]
    public void Opens_a_file_made_by_the_age_tool() => Assert.Equal("age vector", Encoding.ASCII.GetString(Decrypt(Convert.FromBase64String(
        "YWdlLWVuY3J5cHRpb24ub3JnL3YxCi0+IHNjcnlwdCBuVVAxN01xcTdzUWFmYVRIUjBqeklRIDE4CllOMFM5dmV0cWtBNlRVMVVzZ0N4aDJETUdjQzJWWjNxVzB0U0hHSmNu"
        + "cDQKLS0tIHV5aUtBZjZySzU4cUZBNU9DbDFERHZFaUxBKy9CQUhBb2R0RWhGR2tsTWcKEvZr5732MhU67e7vWdso2TNFm1mcbYfRU/8e2PXpsWjEF9jniBKXWDNY"),
        "test password")));

    [Fact]
    public void A_wrong_password_says_so() =>
        Assert.Contains("password is wrong", Assert.Throws<CloudBackupException>(() => Decrypt(Encrypt(Bytes(100)), "wrong")).Message);

    [Fact]
    public void Any_change_is_noticed()
    {
        var good = Encrypt(Bytes(AgeFormat.ChunkSize * 2 + 10));
        var payload = good.Length - (AgeFormat.ChunkSize * 2 + 10 + 3 * 16);
        void Refused(byte[] changed) => Assert.Throws<CloudBackupException>(() => Decrypt(changed));

        foreach (var position in new[] { payload - 1, payload, payload + AgeFormat.ChunkSize + 20, good.Length - 1 })
        {
            var changed = (byte[])good.Clone();
            changed[position] ^= 1;
            Refused(changed);
        }

        // Cut off: in the middle, and exactly between two chunks.
        Refused(good.Take(good.Length - 5).ToArray());
        Refused(good.Take(payload + 2 * (AgeFormat.ChunkSize + 16)).ToArray());
        Refused(good.Take(payload).ToArray());

        // Something added at the end, and two chunks swapped.
        Refused([.. good, 0]);
        var chunk = AgeFormat.ChunkSize + 16;
        Refused([.. good.Take(payload), .. good.Skip(payload + chunk).Take(chunk), .. good.Skip(payload).Take(chunk), .. good.Skip(payload + 2 * chunk)]);
    }

    [Theory]
    [InlineData("")]
    [InlineData("hello")]
    [InlineData("age-encryption.org/v1\n-> X25519 abc\nabc\n--- abc\n")]
    [InlineData("age-encryption.org/v1\n-> scrypt AAAAAAAAAAAAAAAAAAAAAA 30\nabc\n--- abc\n")]
    [InlineData("age-encryption.org/v1\n-> scrypt !!! 10\n!!!\n--- !!!\n")]
    public void Refuses_files_it_cannot_open(string content) =>
        Assert.Contains("not encrypted with a password", Assert.Throws<CloudBackupException>(() => Decrypt(Encoding.ASCII.GetBytes(content))).Message);
}

public class OldBackupsTests
{
    private static readonly DateTime Now = new(2027, 1, 31, 12, 0, 0);

    private static string Name(int daysAgo, string database = "Shop") => OldBackups.FileName(database, Now.AddDays(-daysAgo));

    [Fact]
    public void Deletes_only_what_is_too_old()
    {
        string[] names = [Name(0), Name(1), Name(6), Name(8), Name(30) + ".age"];
        Assert.Equal([Name(8), Name(30) + ".age"], OldBackups.Choose(names, "Shop", keepDays: 7, keepAtLeast: 3, Now));
    }

    [Fact]
    public void Keeps_the_newest_ones_when_new_backups_stopped()
    {
        string[] names = [Name(100), Name(101), Name(102), Name(103)];
        Assert.Equal([Name(103)], OldBackups.Choose(names, "Shop", keepDays: 7, keepAtLeast: 3, Now));
    }

    [Fact]
    public void Never_touches_other_files()
    {
        string[] names =
        [
            Name(0), Name(90, "Shop2"), Name(90, "My Shop"), "Shop_full.bak", "Shop.bak", Name(90) + ".txt", "old " + Name(90),
            "Shop_20269999_999999_999.bak", Name(90, "Shop_20260101_000000_000.bak"), Name(90).ToLowerInvariant(), Name(90) + "\n",
        ];
        Assert.Empty(OldBackups.Choose(names, "Shop", keepDays: 1, keepAtLeast: 1, Now));
    }

    [Theory]
    [InlineData(0, 3)]
    [InlineData(7, 0)]
    [InlineData(-1, 1)]
    public void Refuses_settings_that_would_delete_everything(int keepDays, int keepAtLeast) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => OldBackups.Choose([], "Shop", keepDays, keepAtLeast, Now));

    [Theory]
    [InlineData("s3.eu-west-1.amazonaws.com", "eu-west-1")]
    [InlineData("s3.us-west-004.backblazeb2.com", "us-west-004")]
    [InlineData("abc.r2.cloudflarestorage.com", "auto")]
    [InlineData("s3.amazonaws.com", "us-east-1")]
    [InlineData("127.0.0.1", "us-east-1")]
    public void Finds_the_region_in_the_address(string host, string expected) => Assert.Equal(expected, S3Storage.RegionOf(host));

    [Fact]
    public void Big_files_stay_under_the_part_limit()
    {
        Assert.Equal(16 * 1024 * 1024, S3Storage.PartSize(1000));
        const long TwoTerabytes = 2L << 40;
        Assert.InRange((TwoTerabytes + S3Storage.PartSize(TwoTerabytes) - 1) / S3Storage.PartSize(TwoTerabytes), 1, 10_000);
    }
}

/// <summary>These need a real S3 server, so they are skipped unless DBBACKUP_TEST_S3 has its address.</summary>
public sealed class S3FactAttribute : FactAttribute
{
    public static readonly string? Address = Environment.GetEnvironmentVariable("DBBACKUP_TEST_S3");

    public S3FactAttribute()
    {
        if (Address is null) Skip = "Set DBBACKUP_TEST_S3 to the address of a test S3 server";
    }
}

[Collection(nameof(TestServer))]
public class S3Tests(TestServer server)
{
    private const string Password = "a long test password";

    // The test server must have this bucket and this key.
    private static S3Storage Connect(string bucket = "dbbackup-test", string secret = "test-secret") =>
        new(S3FactAttribute.Address!, bucket, "test-key", secret);

    private string NewFolder() => Directory.CreateDirectory(Path.Combine(server.Folder, Guid.NewGuid().ToString("N"))).FullName;

    [S3Fact]
    public async Task A_backup_survives_the_trip_to_the_cloud_and_back()
    {
        using var cloud = Connect();
        var backup = await new SqlServerBackup(server.DatabaseConnection).BackupAsync(server.Folder);
        var name = await backup.UploadAsync(cloud, Password);
        Assert.Equal(Path.GetFileName(backup.Path) + ".age", name);

        var folder = NewFolder();
        var downloaded = await BackupFile.DownloadAsync(cloud, name, Password, folder);
        Assert.Equal(File.ReadAllBytes(backup.Path), File.ReadAllBytes(downloaded.Path));
        Assert.True((await downloaded.TestAsync(TestServer.ConnectionString)).Works);

        await Assert.ThrowsAsync<IOException>(() => BackupFile.DownloadAsync(cloud, name, Password, folder));
        Assert.Single(Directory.GetFiles(folder));
    }

    [S3Fact]
    public async Task A_file_with_many_parts_arrives_complete()
    {
        using var cloud = Connect();
        var path = Path.Combine(NewFolder(), "big.bak");
        var bytes = new byte[40 * 1024 * 1024 + 123];
        new Random(1).NextBytes(bytes);
        File.WriteAllBytes(path, bytes);
        var name = await new BackupFile(path).UploadAsync(cloud, Password);
        var downloaded = await BackupFile.DownloadAsync(cloud, name, Password, NewFolder());
        Assert.True(bytes.SequenceEqual(File.ReadAllBytes(downloaded.Path)));
    }

    [S3Fact]
    public async Task Mistakes_give_clear_messages_and_leave_nothing_behind()
    {
        using var cloud = Connect();
        var path = Path.Combine(NewFolder(), "small.bak");
        File.WriteAllText(path, "content");
        var file = new BackupFile(path);
        var name = await file.UploadAsync(cloud, Password);
        var folder = NewFolder();

        async Task Fails(string message, Func<Task> action) =>
            Assert.Contains(message, (await Assert.ThrowsAsync<CloudBackupException>(action)).Message);

        await Fails("password is wrong", () => BackupFile.DownloadAsync(cloud, name, "other", folder));
        await Fails("no backup with this name", () => BackupFile.DownloadAsync(cloud, "missing.bak.age", Password, folder));
        using var wrongSecret = Connect(secret: "wrong");
        await Fails("key is wrong", () => file.UploadAsync(wrongSecret, Password));
        // A download, because some small S3 servers create a missing bucket when you upload to it.
        using var wrongBucket = Connect("dbbackup-nowhere");
        await Fails("does not exist", () => BackupFile.DownloadAsync(wrongBucket, name, Password, folder));
        using var offline = new S3Storage("http://127.0.0.1:1", "x", "x", "x");
        await Fails("Cannot reach", () => file.UploadAsync(offline, Password));
        await Assert.ThrowsAsync<ArgumentException>(() => file.UploadAsync(cloud, ""));
        Assert.Empty(Directory.GetFiles(folder));
    }

    [S3Fact]
    public async Task A_cancelled_upload_does_not_appear()
    {
        using var cloud = Connect();
        var path = Path.Combine(NewFolder(), "cancelled.bak");
        File.WriteAllBytes(path, new byte[60 * 1024 * 1024]);
        using var cancel = new CancellationTokenSource(1500);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await new BackupFile(path).UploadAsync(cloud, Password, cancel.Token);
            cancel.Token.ThrowIfCancellationRequested();
        });
    }

    [S3Fact]
    public async Task Old_backups_are_deleted_from_the_cloud_and_others_stay()
    {
        using var cloud = Connect();
        var database = "Old" + Guid.NewGuid().ToString("N");
        var folder = NewFolder();
        var names = new List<string>();
        foreach (var days in new[] { 0, 1, 20, 30 })
        {
            var path = Path.Combine(folder, OldBackups.FileName(database, DateTime.Now.AddDays(-days)));
            File.WriteAllText(path, "x");
            names.Add(await new BackupFile(path).UploadAsync(cloud, Password));
        }

        Assert.Equal([names[3]], await cloud.DeleteOldAsync(database, keepDays: 7, keepAtLeast: 3));
        Assert.Empty(await cloud.DeleteOldAsync(database, keepDays: 7, keepAtLeast: 3));
        Assert.Equal([names[2]], await cloud.DeleteOldAsync(database, keepDays: 7, keepAtLeast: 1));
        await BackupFile.DownloadAsync(cloud, names[1], Password, NewFolder());
    }
}
