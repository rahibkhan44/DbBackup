# DbBackup

Back up a SQL Server database, and **prove the backup works** by restoring it.

A backup file can look fine and still be useless on the day you need it. DbBackup restores a temporary copy, checks it for damage, counts the rows and deletes the copy again.

- **Works with backups you already have**, from any SQL Server tool.
- **Any folder, or your own cloud:** S3, Azure, Google Drive or OneDrive. Files are encrypted before they leave your computer.
- **Your data stays with you.** It goes only to the places you choose. There is no DbBackup server.
- **Plain answers.** `Works`, `Broken` or `NotTested`, with a reason a person can understand.
- **New and old .NET.** Targets .NET 8 and .NET Framework 4.7.2.

> Version 0.1. It is new, so try it with a test database first.

```sh
dotnet add package DbBackup
```

## Make a backup and test it

```csharp
using DbBackup;

var database = new SqlServerBackup("Server=.;Database=Shop;Integrated Security=true;TrustServerCertificate=true");
var backup = await database.BackupAsync(@"D:\Backups");

var result = await backup.TestAsync(@"Server=(localdb)\MSSQLLocalDB;Integrated Security=true");

Console.WriteLine(result);
// Works: Shop, backed up 2027-01-31 02:00, 12 tables, 4500 rows

if (!result.Works) SendAlert(result.Problem);
```

## Test a backup you already have

```csharp
var newest = BackupFile.NewestIn(@"D:\Backups", "Shop_*.bak");

if (newest is null) SendAlert("There is no backup");
else
{
    var result = await newest.TestAsync(@"Server=(localdb)\MSSQLLocalDB;Integrated Security=true");
    if (!result.Works) SendAlert(result.Problem);
    else if (result.BackedUpAt < DateTime.Now.AddDays(-2)) SendAlert("The newest backup is too old");
}
```

## Send it to the cloud

```csharp
if (result.Works)
{
    using var cloud = new S3Storage(
        address: "https://ACCOUNT.r2.cloudflarestorage.com",
        bucket: "shop-backups",
        accessKey: Environment.GetEnvironmentVariable("S3_KEY")!,
        secretKey: Environment.GetEnvironmentVariable("S3_SECRET")!);

    await backup.UploadAsync(cloud, password);
    await cloud.KeepNewestAsync("Shop", 10);
}
```

The other clouds work the same way:

| Cloud | Create it with | You need |
|---|---|---|
| Amazon S3, Cloudflare R2, Backblaze B2 and similar | `new S3Storage(address, bucket, accessKey, secretKey)` | A bucket and a key |
| Azure | `new AzureStorage(containerLink)` | The "Blob SAS URL" of a container |
| Google Drive | `new GoogleDriveStorage(clientId, clientSecret, tokenFile)` | A "Desktop app" client in the Google Cloud console, with the Drive API switched on |
| OneDrive | `new OneDriveStorage(clientId, tokenFile)` | An app in Microsoft Entra: type "Mobile and desktop", redirect address `http://localhost`, permission `Files.ReadWrite.AppFolder` |

For Google Drive and OneDrive the user signs in once, in the browser:

```csharp
if (!drive.IsSignedIn) await drive.SignInAsync();
```

After that, uploads need nobody. If a user ends the permission, you get a `CloudBackupException` that says "Sign in again", so show that message to a person.
While a Google project has the status "Testing", Google ends every sign-in after 7 days. Set it to "In production" before you give the app to users.

> **How this was tested:** Google Drive with a real account, S3 with a SeaweedFS server and Azure with Microsoft's emulator. OneDrive only with a strict imitation, **not yet with a real account**.

### Get it back

```csharp
var file = await BackupFile.DownloadAsync(cloud, "Shop_20270131_020000_000.bak.age", password, @"D:\Restore");
```

Files use the public [age](https://age-encryption.org) format. So you can also open them without DbBackup: `age -d -o Shop.bak Shop.bak.age`

**Keep a copy of the password away from this computer. Nobody can open the backup without it, and there is no way to reset it.**

## Delete old backups

```csharp
// Keep the latest 10 and delete the rest
database.KeepNewest(@"D:\Backups", 10);                  // in a folder
await cloud.KeepNewestAsync("Shop", 10);                 // in the cloud

// Or keep everything from the last 30 days
database.DeleteOld(@"D:\Backups", keepDays: 30);
await cloud.DeleteOldAsync("Shop", keepDays: 30);
```

DbBackup has no timer. [This guide](https://github.com/rahibkhan44/DbBackup/blob/main/docs/nightly.md) shows a small program that Windows Task Scheduler runs every night.

- With `keepDays`, the newest 3 always stay, even if they are old. So if backups stop working, the last good ones do not disappear. Change it with `keepAtLeast`.
- Only files that DbBackup made and named for this database are deleted.
- **Safer for S3 and Azure:** use a key that can only add files, and let a lifecycle rule of the service delete old ones. Then someone who breaks into your computer cannot delete your backups.

## The answers

| `Status` | Meaning |
|---|---|
| `Works` | It was restored and no damage was found |
| `Broken` | It is damaged, incomplete or not a backup |
| `NotTested` | The test could not be finished, for example because the disk is full. Nothing is known about the backup |

`Problem` explains it in plain words. `Details` has SQL Server's own messages. `Tables` lists every table with its number of rows.
`Warning` is set when the backup works, but the database has a setting that can hide damage. See [Page checksums](#page-checksums).

## The test server

Use a SQL Server that is **not** your live one. [LocalDB](https://learn.microsoft.com/sql/database-engine/configure-windows/sql-server-express-localdb) is free and enough for smaller databases. The test server needs:

- the same version as the live server, or a newer one
- permission to read the backup file
- enough free disk space for the whole database, which can be much bigger than the backup file
- a login that may restore and check databases. So far it has only been tested with an administrator (`sysadmin`) login

The copy gets a new name that starts with `DbBackupTest_`, and new files. An existing database is never replaced.
If the program is closed in the middle of a test, that copy stays on the test server and you can delete it.

## Why not `RESTORE VERIFYONLY`?

It is a quick check that does not restore anything. In our tests we change one letter inside a backup made without checksums. `VERIFYONLY` says the file is fine. DbBackup reports it as broken.

## Page checksums

SQL Server can only notice a changed letter or number if the page it is on has a checksum. Without one, the wrong value looks like normal data, and even `DBCC CHECKDB` finds nothing.

New databases use page checksums. One that started on a very old SQL Server may not, and then `Works` comes with a `Warning`. To fix it:

```sql
ALTER DATABASE Shop SET PAGE_VERIFY CHECKSUM;
ALTER INDEX ALL ON dbo.Orders REBUILD;   -- for every table
```

The rebuild matters, because a page gets its checksum only when it is written again. A table without a clustered index also needs `ALTER TABLE dbo.Orders REBUILD`. Rebuilding a big table takes time and can block its users.

**What DbBackup cannot see:** if the setting is on but old pages were never written again, there is no warning. A rebuild also cannot repair values that are already wrong.

## Using an AI coding agent?

The package includes a short [skill](https://github.com/rahibkhan44/DbBackup/blob/main/src/DbBackup/skills/dbbackup-usage/SKILL.md) that shows an agent how to use it safely. To copy it into your repository:

```sh
dotnet tool install --global dotnet-package-skills --prerelease
dotnet-package-skills install
```

## Good to know

- **SQL Server writes the backup file, not your app.** The folder must be one that the SQL Server computer can reach, and its service account needs permission to write there.
- Backups are full, `COPY_ONLY` and made with `CHECKSUM`. They do not disturb your other backup jobs.
- A backup never replaces an older file in your folder.
- Only full backups are tested. Differential and log backups are not supported yet.
- Encrypted (TDE) databases need their certificate on the test server.
- While a test runs, a full copy of your data is on the test server. Protect it like the real one.
- Only test backups you trust. A backup can contain harmful code, like any database.
- Row counts come from SQL Server's own statistics and can be slightly off in rare cases.
- Uploading reads the file from the computer your app runs on, so it must see the same path as SQL Server.
- In S3, uploading a file with the same name again replaces the old one. The names DbBackup makes have the date and time in them.

## Development

The tests need Windows and LocalDB. They create a LocalDB instance called `DbBackupTest` and use nothing else.
The S3 and Azure tests are skipped unless `DBBACKUP_TEST_S3` and `DBBACKUP_TEST_AZURE` point to test servers.

```sh
dotnet test test/DbBackup.Tests
```

MIT license.
