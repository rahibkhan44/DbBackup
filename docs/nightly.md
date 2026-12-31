# Back up and test every night

DbBackup has no timer of its own. This guide makes a small program and lets Windows Task Scheduler run it every night.

## 1. Make the program

```sh
dotnet new console -n ShopBackup
cd ShopBackup
dotnet add package DbBackup
```

Replace `Program.cs` with this, and change the first three lines:

```csharp
using DbBackup;

const string live = @"Server=.;Database=Shop;Integrated Security=true;TrustServerCertificate=true";
const string test = @"Server=(localdb)\MSSQLLocalDB;Integrated Security=true";
const string folder = @"D:\Backups";

try
{
    var database = new SqlServerBackup(live);
    var backup = await database.BackupAsync(folder);
    var result = await backup.TestAsync(test);
    Log(result.ToString());

    if (result.Works)
    {
        database.KeepNewest(folder, 10);
        return 0;
    }

    // Under another name, a broken file is never counted as one of the 10 good ones.
    if (result.Status == TestStatus.Broken) File.Move(backup.Path, backup.Path + ".broken");
    return 1;
}
catch (Exception e)
{
    Log($"Failed: {e.Message}");
    return 2;
}

void Log(string text) => File.AppendAllText(Path.Combine(folder, "backup-log.txt"), $"{DateTime.Now:yyyy-MM-dd HH:mm} {text}{Environment.NewLine}");
```

Old backups are only deleted after the new one has passed its test.

Then build it into a folder that stays:

```sh
dotnet publish -c Release -o C:\Tools\ShopBackup
```

Start `C:\Tools\ShopBackup\ShopBackup.exe` once by hand and look at `backup-log.txt` in your backup folder.

## 2. Run it every night

In PowerShell:

```powershell
$action   = New-ScheduledTaskAction -Execute "C:\Tools\ShopBackup\ShopBackup.exe"
$trigger  = New-ScheduledTaskTrigger -Daily -At "02:00"
$settings = New-ScheduledTaskSettingsSet -StartWhenAvailable -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries
Register-ScheduledTask -TaskName "Shop backup" -Action $action -Trigger $trigger -Settings $settings
```

`-StartWhenAvailable` matters for a shop computer that is off at night: the backup then runs soon after the computer is on again.

Try it now, without waiting for the night:

```powershell
Start-ScheduledTask -TaskName "Shop backup"
Get-ScheduledTaskInfo -TaskName "Shop backup" | Select-Object LastRunTime, LastTaskResult
```

| `LastTaskResult` | Meaning |
|---|---|
| `0` | The backup was made and it works |
| `1` | The backup is broken, or it could not be tested. The log says which |
| `2` | No backup was made. The log says why |
| `267009` | It is still running |

## Good to know

- **Made like this, the task only runs while you are signed in to Windows.** A locked screen is fine. To run it without anyone signed in, open the task in Task Scheduler and choose "Run whether user is logged on or not".
- **The account that runs the task** needs access to both servers and to the folder. LocalDB belongs to one Windows user, so use the same account you tested with.
- **SQL Server writes the backup itself**, so its service also needs permission to write to the folder.
- **A log only helps if someone reads it.** Send yourself a message where the program returns 1 or 2. Also check now and then that the last line is from last night, because a program that never started cannot warn you.
- **"Works" with a "Warning" in the log** means the backup is fine, but the database has a setting that can hide damage. The README explains [how to fix it](https://github.com/rahibkhan44/DbBackup#page-checksums).
- **A backup on the same computer is not enough.** If you use `UploadAsync`, call it inside `if (result.Works)`.
- **Is the database too big to test every night?** Make the backup every night and test the newest one once a week.

To remove the task: `Unregister-ScheduledTask -TaskName "Shop backup"`
