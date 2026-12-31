---
name: dbbackup-usage
description: >
  Correct usage of the DbBackup .NET package: back up a SQL Server database, prove that a .bak file works
  by restoring a temporary copy, upload it encrypted to S3, Cloudflare R2, Backblaze B2, Azure, Google Drive
  or OneDrive, and delete old backups safely. Use when writing or reviewing code with SqlServerBackup,
  BackupFile, TestAsync, S3Storage or CloudStorage, or when adding a nightly backup or a restore test to a
  project that references DbBackup.
---

# DbBackup

This page is enough for normal use. The package's README has the background.

## Nightly job

Start from this. The order matters: nothing is uploaded or deleted until the new backup has passed its test.

```csharp
using DbBackup;

var database = new SqlServerBackup(liveConnectionString);         // must include Database=
try
{
    var backup = await database.BackupAsync(@"D:\Backups");       // throws BackupFailedException
    var result = await backup.TestAsync(testServerConnectionString);

    if (result.Status == TestStatus.Broken)
    {
        // Renamed, so that cleanup never counts it as one of the good backups.
        File.Move(backup.Path, backup.Path + ".broken");
        Alert($"Tonight's backup is damaged: {result.Problem}");
        return 1;
    }

    if (!result.Works)                                            // NotTested
    {
        Alert($"Tonight's backup could not be checked: {result.Problem}");
        return 1;
    }

    database.KeepNewest(@"D:\Backups", 10);

    using var cloud = new S3Storage(address, bucket, accessKey, secretKey);
    await backup.UploadAsync(cloud, password);                    // throws CloudBackupException
    await cloud.KeepNewestAsync(database.Database, 10);
    return 0;
}
catch (Exception e) when (e is BackupFailedException or CloudBackupException or IOException)
{
    Alert(e.Message);                                             // already in plain words
    return 2;
}
```

"Keep two weeks" is `DeleteOld(folder, keepDays: 14)` and `DeleteOldAsync(database, keepDays: 14)`. The newest 3 always stay.

## Rules

- **Ask before you run it.** Running the code writes a backup file on the live server's computer, and `TestAsync` creates and drops a database on the test server.
- **The local backup comes first.** A missing cloud setting or a failed upload must never stop the backup and its test. Check cloud settings just before the upload.
- **The test server must not be the live server.** LocalDB is fine for small databases. It must be the same SQL Server version or newer.
- **`NotTested` is not `Broken`.** It says nothing about the backup, for example because the test server was off. Keep the file, and do not tell the user it is damaged.
- **Pass on `result.Warning`.** It is set when the backup works but the database does not use page checksums, so some damage cannot be found. `result.ToString()` includes it. The fix changes the live database, so tell the user and do not run it yourself.
- **SQL Server writes the file, not the app.** The folder is a full path on the SQL Server computer, and its service account needs write permission. `UploadAsync`, `KeepNewest` and `DeleteOld` run in the app, so the app must see the same path.
- **Read keys and the password from the environment or a secret store.** Never write them in code. Tell the user to keep a copy of the password on another device: without it, nobody can open the cloud copy.
- **DbBackup has no timer.** Use Windows Task Scheduler or the app's own scheduler. Do not add retries around uploads, because short network failures are retried already.

## Other calls

| Need | Code |
|---|---|
| Test a backup made by another tool | `new BackupFile(path)` or `BackupFile.NewestIn(folder, "Shop_*.bak")`, which is null if there is none |
| Notice that backups stopped | compare `result.BackedUpAt` with the time now |
| Get a backup back | `await BackupFile.DownloadAsync(cloud, name, password, folder)`, where `UploadAsync` returned `name` |
| Azure | `new AzureStorage(containerSasUrl)` |
| Google Drive | `new GoogleDriveStorage(clientId, clientSecret, tokenFile)`, then `if (!drive.IsSignedIn) await drive.SignInAsync();` once, with a person at the screen |
| OneDrive | `new OneDriveStorage(clientId, tokenFile)`, with the same sign-in |

## Not supported

Differential and log backups, databases other than SQL Server, and a `RESTORE` over an existing database. Say so instead of working around it.
