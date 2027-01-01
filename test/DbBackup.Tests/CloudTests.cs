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

    // More young backups than keepAtLeast, so only the days can protect them.
    [Fact]
    public void Keeps_every_young_backup_even_when_there_are_many()
    {
        var names = Enumerable.Range(0, 11).Select(day => Name(day)).ToList();
        Assert.Equal([Name(8), Name(9), Name(10)], OldBackups.Choose(names, "Shop", keepDays: 7, keepAtLeast: 3, Now));
        Assert.Empty(OldBackups.Choose(names, "Shop", keepDays: 30, keepAtLeast: 3, Now));
    }

    [Fact]
    public void Keeps_the_newest_ones_when_new_backups_stopped()
    {
        string[] names = [Name(100), Name(101), Name(102), Name(103)];
        Assert.Equal([Name(103)], OldBackups.Choose(names, "Shop", keepDays: 7, keepAtLeast: 3, Now));
    }

    [Fact]
    public void Keeps_the_latest_10_and_deletes_the_11th()
    {
        var names = Enumerable.Range(0, 10).Select(day => Name(day)).ToList();
        Assert.Empty(OldBackups.AllButNewest(names, "Shop", 10));
        names.Insert(0, Name(-1));
        Assert.Equal([Name(9)], OldBackups.AllButNewest(names, "Shop", 10));

        // Also when many were made on one day, and never a file of another database.
        var sameDay = Enumerable.Range(0, 15).Select(minute => OldBackups.FileName("Shop", Now.AddMinutes(minute))).ToList();
        Assert.Equal(sameDay.Take(5), OldBackups.AllButNewest([.. sameDay, Name(90, "Shop2")], "Shop", 10).OrderBy(n => n));
        Assert.Throws<ArgumentOutOfRangeException>(() => OldBackups.AllButNewest(names, "Shop", 0));
    }

    [Fact]
    public void Never_touches_other_files()
    {
        string[] names =
        [
            Name(0), Name(90, "Shop2"), Name(90, "My Shop"), "Shop_full.bak", "Shop.bak", Name(90) + ".txt", Name(90) + ".broken", "old " + Name(90),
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
        Assert.Equal(500, CloudStorage.PartSize(1000, smallest: 500, mostParts: 10_000));
        const long TwoTerabytes = 2L << 40;
        var size = CloudStorage.PartSize(TwoTerabytes, smallest: 500, mostParts: 10_000);
        Assert.InRange((TwoTerabytes + size - 1) / size, 9_000, 10_000);
    }
}

/// <summary>These need a real server, so they are skipped unless an environment variable has its address.</summary>
public sealed class CloudFactAttribute : FactAttribute
{
    /// <summary>Address of an S3 server with the bucket "dbbackup-test", the key "test-key" and the secret "test-secret".</summary>
    public static readonly string? S3 = Environment.GetEnvironmentVariable("DBBACKUP_TEST_S3");

    /// <summary>A Blob SAS URL of an Azure or Azurite container, with all permissions.</summary>
    public static readonly string? Azure = Environment.GetEnvironmentVariable("DBBACKUP_TEST_AZURE");

    public CloudFactAttribute()
    {
        if (S3 is null || Azure is null) Skip = "Set DBBACKUP_TEST_S3 and DBBACKUP_TEST_AZURE to test servers";
    }
}

public class S3Tests(TestServer server) : CloudTests(server)
{
    protected override CloudStorage Connect() => Connect("dbbackup-test", "test-secret");

    private static S3Storage Connect(string bucket, string secret) => new(CloudFactAttribute.S3!, bucket, "test-key", secret);

    [CloudFact]
    public async Task Mistakes_have_clear_messages()
    {
        var file = NewFile("small.bak");
        using var wrongSecret = Connect("dbbackup-test", "wrong");
        await FailsAsync("key is wrong", () => file.UploadAsync(wrongSecret, Password));
        // A download, because some small S3 servers create a missing bucket when you upload to it.
        using var wrongBucket = Connect("dbbackup-nowhere", "test-secret");
        await FailsAsync("does not exist", () => BackupFile.DownloadAsync(wrongBucket, "a.bak.age", Password, NewFolder()));
        using var offline = new S3Storage("http://127.0.0.1:1", "x", "x", "x");
        await FailsAsync("Cannot reach", () => file.UploadAsync(offline, Password));
    }
}

public class AzureTests(TestServer server) : CloudTests(server)
{
    protected override CloudStorage Connect() => new AzureStorage(CloudFactAttribute.Azure!);

    [CloudFact]
    public async Task Mistakes_have_clear_messages()
    {
        var file = NewFile($"{Guid.NewGuid():N}.bak");
        using var cloud = Connect();
        await file.UploadAsync(cloud, Password);
        await FailsAsync("already in the container", () => file.UploadAsync(cloud, Password));
        using var wrongKey = new AzureStorage(CloudFactAttribute.Azure!.Replace("sig=", "sig=x"));
        await FailsAsync("did not accept the link", () => file.UploadAsync(wrongKey, Password));
        using var offline = new AzureStorage("http://127.0.0.1:1/container?sig=x");
        offline.Web.Wait = _ => TimeSpan.Zero;
        await FailsAsync("Cannot reach", () => file.UploadAsync(offline, Password));
    }
}

/// <summary>What every cloud must be able to do.</summary>
[Collection(nameof(TestServer))]
public abstract class CloudTests(TestServer server)
{
    protected const string Password = "a long test password";

    protected abstract CloudStorage Connect();

    protected string NewFolder() => Directory.CreateDirectory(Path.Combine(server.Folder, Guid.NewGuid().ToString("N"))).FullName;

    protected BackupFile NewFile(string name, int length = 10)
    {
        var bytes = new byte[length];
        new Random(length).NextBytes(bytes);
        var path = Path.Combine(NewFolder(), name);
        File.WriteAllBytes(path, bytes);
        return new BackupFile(path);
    }

    protected static async Task FailsAsync(string message, Func<Task> action) =>
        Assert.Contains(message, (await Assert.ThrowsAsync<CloudBackupException>(action)).Message);

    [CloudFact]
    public async Task A_backup_survives_the_trip_to_the_cloud_and_back()
    {
        using var cloud = Connect();
        var backup = await new SqlServerBackup(server.DatabaseConnection).BackupAsync(server.Folder);
        var name = await backup.UploadAsync(cloud, Password);
        Assert.Equal(Path.GetFileName(backup.Path) + ".age", name);

        var folder = NewFolder();
        var downloaded = await BackupFile.DownloadAsync(cloud, name, Password, folder);
        Assert.True(File.ReadAllBytes(backup.Path).SequenceEqual(File.ReadAllBytes(downloaded.Path)));
        Assert.True((await downloaded.TestAsync(TestServer.ConnectionString)).Works);

        await Assert.ThrowsAsync<IOException>(() => BackupFile.DownloadAsync(cloud, name, Password, folder));
        Assert.Single(Directory.GetFiles(folder));
    }

    [CloudFact]
    public async Task A_file_with_many_parts_arrives_complete()
    {
        using var cloud = Connect();
        var file = NewFile($"big {Guid.NewGuid():N} #1 100%.bak", 40 * 1024 * 1024 + 123);
        var name = await file.UploadAsync(cloud, Password);
        var downloaded = await BackupFile.DownloadAsync(cloud, name, Password, NewFolder());
        Assert.True(File.ReadAllBytes(file.Path).SequenceEqual(File.ReadAllBytes(downloaded.Path)));
    }

    [CloudFact]
    public async Task A_failed_download_leaves_nothing_behind()
    {
        using var cloud = Connect();
        var file = NewFile($"{Guid.NewGuid():N}.bak");
        var name = await file.UploadAsync(cloud, Password);
        var folder = NewFolder();
        await FailsAsync("password is wrong", () => BackupFile.DownloadAsync(cloud, name, "other", folder));
        await FailsAsync("no backup with this name", () => BackupFile.DownloadAsync(cloud, "missing.bak.age", Password, folder));
        await Assert.ThrowsAsync<ArgumentException>(() => file.UploadAsync(cloud, ""));
        Assert.Empty(Directory.GetFiles(folder));
    }

    [CloudFact]
    public async Task A_cancelled_upload_does_not_appear()
    {
        using var cloud = Connect();
        var file = NewFile($"{Guid.NewGuid():N}.bak", 200 * 1024 * 1024);
        using var cancel = new CancellationTokenSource(2500);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => file.UploadAsync(cloud, Password, cancel.Token));
        await FailsAsync("no backup with this name", () => BackupFile.DownloadAsync(cloud, Path.GetFileName(file.Path) + ".age", Password, NewFolder()));
    }

    [CloudFact]
    public async Task Old_backups_are_deleted_and_others_stay()
    {
        using var cloud = Connect();
        var database = "Old" + Guid.NewGuid().ToString("N");
        var names = new List<string>();
        foreach (var days in new[] { 0, 1, 20, 30 })
        {
            names.Add(await NewFile(OldBackups.FileName(database, DateTime.Now.AddDays(-days))).UploadAsync(cloud, Password));
        }

        Assert.Equal([names[3]], await cloud.DeleteOldAsync(database, keepDays: 7, keepAtLeast: 3));
        Assert.Empty(await cloud.DeleteOldAsync(database, keepDays: 7, keepAtLeast: 3));
        Assert.Equal([names[2]], await cloud.DeleteOldAsync(database, keepDays: 7, keepAtLeast: 1));
        Assert.Equal([names[1]], await cloud.KeepNewestAsync(database, 1));
        await BackupFile.DownloadAsync(cloud, names[0], Password, NewFolder());
    }
}
