using System.Text;
using Xunit;
using static DbBackup.Tests.FakeDrive;

namespace DbBackup.Tests;

/// <summary>Google Drive and OneDrive, against a strict imitation. The real services need a person who signs in.</summary>
public sealed class DriveTests : IDisposable
{
    private const string Password = "a long test password";
    private const int Megabyte = 1024 * 1024;
    private readonly string _folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "dbbackup-" + Guid.NewGuid().ToString("N"))).FullName;

    private string TokenFile => Path.Combine(_folder, "account", "token");

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private static FakeDrive NewFake(string kind) => kind == "Google" ? new FakeGoogle() : new FakeMicrosoft { RotatesTokens = true };

    private CloudStorage Connect(FakeDrive fake)
    {
        if (fake is FakeGoogle)
        {
            var google = new GoogleDriveStorage("client", "secret", TokenFile, fake);
            google.Web.Wait = _ => TimeSpan.Zero;
            return google;
        }

        var microsoft = new OneDriveStorage("client", TokenFile, fake);
        microsoft.Web.Wait = _ => TimeSpan.Zero;
        return microsoft;
    }

    private static Task SignInAsync(CloudStorage cloud, Action<string> browser) =>
        cloud is GoogleDriveStorage google ? google.SignInAsync(browser) : ((OneDriveStorage)cloud).SignInAsync(browser);

    private static bool IsSignedIn(CloudStorage cloud) => cloud is GoogleDriveStorage google ? google.IsSignedIn : ((OneDriveStorage)cloud).IsSignedIn;

    private async Task<(FakeDrive Fake, CloudStorage Cloud)> SignedInAsync(string kind)
    {
        var fake = NewFake(kind);
        var cloud = Connect(fake);
        await SignInAsync(cloud, address => fake.SignIn(address));
        return (fake, cloud);
    }

    private BackupFile NewFile(string name, int length = 10)
    {
        var bytes = new byte[length];
        new Random(length).NextBytes(bytes);
        var path = Path.Combine(_folder, name);
        File.WriteAllBytes(path, bytes);
        return new BackupFile(path);
    }

    private async Task SameAfterDownloadAsync(CloudStorage cloud, BackupFile file, string name)
    {
        var folder = Directory.CreateDirectory(Path.Combine(_folder, Guid.NewGuid().ToString("N"))).FullName;
        var downloaded = await BackupFile.DownloadAsync(cloud, name, Password, folder);
        Assert.True(File.ReadAllBytes(file.Path).SequenceEqual(File.ReadAllBytes(downloaded.Path)));
    }

    private static async Task FailsAsync(string message, Func<Task> action) =>
        Assert.Contains(message, (await Assert.ThrowsAsync<CloudBackupException>(action)).Message);

    [Theory]
    [InlineData("Google")]
    [InlineData("Microsoft")]
    public async Task Sign_in_once_and_every_later_run_works(string kind)
    {
        var fake = NewFake(kind);
        var file = NewFile("Shop's #1 100%.bak", 25 * Megabyte + 5);
        var first = Connect(fake);
        Assert.False(IsSignedIn(first));
        await FailsAsync("first", () => file.UploadAsync(first, Password));
        await SignInAsync(first, address => fake.SignIn(address));

        // Two more runs of the app, long enough apart that the short access token is over.
        string name = "";
        for (var run = 0; run < 2; run++)
        {
            fake.ExpireAccessToken();
            var later = Connect(fake);
            Assert.True(IsSignedIn(later));
            if (run == 0) name = await file.UploadAsync(later, Password);
            await SameAfterDownloadAsync(later, file, name);
        }

        Assert.Equal([name], fake.FileNames);
        Assert.DoesNotContain("refresh-", Encoding.ASCII.GetString(File.ReadAllBytes(TokenFile)));
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(TokenFile)!));
    }

    [Theory]
    [InlineData("Google")]
    [InlineData("Microsoft")]
    public async Task Continues_after_every_kind_of_broken_connection(string kind)
    {
        var (fake, cloud) = await SignedInAsync(kind);
        var file = NewFile("Shop.bak", 25 * Megabyte + 5); // Three parts.
        Fault[][] stories =
        [
            [Fault.LostBeforeArrival, Fault.Busy, Fault.None, Fault.None, Fault.LostBeforeArrival],
            [Fault.AnswerLost, Fault.AnswerLost, Fault.AnswerLost],
            [Fault.HalfArrived, Fault.HalfArrived, Fault.Busy, Fault.None, Fault.HalfArrived, Fault.AnswerLost],
        ];
        foreach (var (story, number) in stories.Select((s, i) => (s, i)))
        {
            var copy = new BackupFile(Path.Combine(_folder, $"Shop{number}.bak"));
            File.Copy(file.Path, copy.Path);
            foreach (var fault in story) fake.Faults.Enqueue(fault);
            var name = await copy.UploadAsync(cloud, Password);
            Assert.Empty(fake.Faults);
            await SameAfterDownloadAsync(cloud, copy, name);
        }
    }

    [Theory]
    [InlineData("Google")]
    [InlineData("Microsoft")]
    public async Task Gives_up_when_the_internet_stays_away(string kind)
    {
        var (fake, cloud) = await SignedInAsync(kind);
        for (var i = 0; i < 50; i++) fake.Faults.Enqueue(Fault.LostBeforeArrival);
        await FailsAsync("Cannot reach", () => NewFile("Shop.bak").UploadAsync(cloud, Password));
        Assert.Empty(fake.FileNames);
        if (kind == "Microsoft") Assert.Equal(0, fake.UnfinishedUploads);
    }

    [Theory]
    [InlineData("Google")]
    [InlineData("Microsoft")]
    public async Task Sign_in_problems_have_clear_messages(string kind)
    {
        var fake = NewFake(kind);
        var cloud = Connect(fake);
        await FailsAsync("was cancelled", () => SignInAsync(cloud, address => fake.SignIn(address, allow: false)));
        fake.PermissionSwitchedOff = true;
        await FailsAsync("was not allowed", () => SignInAsync(cloud, address => fake.SignIn(address)));
        Assert.False(IsSignedIn(cloud));
        fake.PermissionSwitchedOff = false;
        await SignInAsync(cloud, address => fake.SignIn(address));

        fake.Revoked = true;
        fake.ExpireAccessToken();
        await FailsAsync("Sign in again", () => NewFile("a.bak").UploadAsync(Connect(fake), Password));
        await SignInAsync(cloud, address => fake.SignIn(address));
        await NewFile("b.bak").UploadAsync(cloud, Password);
        await FailsAsync("no backup with this name", () => BackupFile.DownloadAsync(cloud, "missing.bak.age", Password, _folder));

        File.WriteAllText(TokenFile, "copied from another computer");
        await FailsAsync("Sign in again", () => NewFile("c.bak").UploadAsync(Connect(fake), Password));
    }

    [Theory]
    [InlineData("Google")]
    [InlineData("Microsoft")]
    public async Task Deletes_old_backups_on_every_page_of_the_list(string kind)
    {
        var (fake, cloud) = await SignedInAsync(kind);
        var names = new List<string>();
        foreach (var days in new[] { 40, 30, 20, 1, 0 })
        {
            names.Add(await NewFile(OldBackups.FileName("Shop", DateTime.Now.AddDays(-days))).UploadAsync(cloud, Password));
        }

        var other = await NewFile("family photo.bak").UploadAsync(cloud, Password);
        var deleted = await cloud.DeleteOldAsync("Shop", keepDays: 7, keepAtLeast: 3);
        Assert.Equal(names.Take(2), deleted.OrderBy(n => n));
        Assert.Equal([.. names.Skip(2), other], fake.FileNames);
        Assert.Equal([names[2]], await cloud.KeepNewestAsync("Shop", 2));
        Assert.Equal([.. names.Skip(3), other], fake.FileNames);
    }

    [Theory]
    [InlineData("Google")]
    [InlineData("Microsoft")]
    public async Task A_download_never_leaves_half_a_file_or_replaces_one(string kind)
    {
        var (_, cloud) = await SignedInAsync(kind);
        var name = await NewFile("Shop.bak").UploadAsync(cloud, Password);
        var folder = Directory.CreateDirectory(Path.Combine(_folder, "downloads")).FullName;

        await FailsAsync("password is wrong", () => BackupFile.DownloadAsync(cloud, name, "other", folder));
        Assert.Empty(Directory.GetFiles(folder));

        var path = Path.Combine(folder, "Shop.bak");
        File.WriteAllText(path, "already here");
        var error = await Assert.ThrowsAsync<IOException>(() => BackupFile.DownloadAsync(cloud, name, Password, folder));
        Assert.Contains(path, error.Message);
        Assert.Equal("already here", File.ReadAllText(path));

        File.Delete(path);
        Assert.Equal(path, (await BackupFile.DownloadAsync(cloud, name, Password, folder)).Path);
        Assert.Equal([path], Directory.GetFiles(folder));
    }

    [Fact]
    public async Task OneDrive_does_not_replace_a_file()
    {
        var (_, cloud) = await SignedInAsync("Microsoft");
        await NewFile("same.bak").UploadAsync(cloud, Password);
        await FailsAsync("already in OneDrive", () => new BackupFile(Path.Combine(_folder, "same.bak")).UploadAsync(cloud, Password));
    }

    [Theory]
    [InlineData("")]
    [InlineData("hello")]
    [InlineData("https://shop.blob.core.windows.net/backups")]
    [InlineData("https://shop.blob.core.windows.net/?sig=secret")]
    public void Azure_refuses_a_wrong_link_without_repeating_it(string link)
    {
        var error = Assert.Throws<ArgumentException>(() => new AzureStorage(link));
        Assert.DoesNotContain("secret", error.Message);
    }
}
