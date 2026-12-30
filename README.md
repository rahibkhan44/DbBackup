# DbBackup

Back up a SQL Server database, and **prove the backup works** by restoring it.

A backup file can look fine and still be useless on the day you need it. DbBackup restores a temporary copy, checks it for damage, counts the rows and deletes the copy again.

- **Works with backups you already have**, from any SQL Server tool.
- **Your data stays with you.** DbBackup sends nothing anywhere. You choose the folder and the test server.
- **Plain answers.** `Works`, `Broken` or `NotTested`, with a reason a person can understand.
- **New and old .NET.** Targets .NET 8 and .NET Framework 4.6.2.

> Version 0.1. It is new, so try it with a test database first.
>
> **Not on NuGet yet.** The install command below will work once it is published. Until this note is gone, please do not install a package called `DbBackup` from NuGet.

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

## The answers

| `Status` | Meaning |
|---|---|
| `Works` | It was restored and no damage was found |
| `Broken` | It is damaged, incomplete or not a backup |
| `NotTested` | The test could not be finished, for example because the disk is full. Nothing is known about the backup |

`Problem` explains it in plain words. `Details` has SQL Server's own messages. `Tables` lists every table with its number of rows.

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

## Good to know

- **SQL Server writes the backup file, not your app.** The folder must be one that the SQL Server computer can reach, and its service account needs permission to write there.
- Backups are full, `COPY_ONLY` and made with `CHECKSUM`. They do not disturb your other backup jobs.
- A backup never replaces an older file, and old files are not deleted for you.
- Only full backups are tested. Differential and log backups are not supported yet.
- Encrypted (TDE) databases need their certificate on the test server.
- While a test runs, a full copy of your data is on the test server. Protect it like the real one.
- Only test backups you trust. A backup can contain harmful code, like any database.
- Row counts come from SQL Server's own statistics and can be slightly off in rare cases.
- Keep one copy of your backups in another place. DbBackup tests them but does not move them.

## Development

The tests need Windows and LocalDB 2022 or newer. They create a LocalDB instance called `DbBackupTest` and use nothing else.

```sh
dotnet test test/DbBackup.Tests
```

MIT license.
