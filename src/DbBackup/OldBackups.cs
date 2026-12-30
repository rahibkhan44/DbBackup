using System.Globalization;
using System.Text.RegularExpressions;

namespace DbBackup;

/// <summary>Chooses which old backups may be deleted.</summary>
internal static class OldBackups
{
    private const string TimeFormat = "yyyyMMdd_HHmmss_fff";

    public static string FileName(string database, DateTime now) =>
        $"{SafeName(database)}_{now.ToString(TimeFormat, CultureInfo.InvariantCulture)}.bak";

    public static string SafeName(string database) =>
        string.Concat(database.Select(c => c < ' ' || "\\/:*?\"<>|".Contains(c) ? '_' : c));

    /// <summary>
    /// Only names that DbBackup itself gave to this database are ever returned.
    /// The age comes from the name, because copying a file changes its date.
    /// </summary>
    public static List<string> Choose(IEnumerable<string> names, string database, int keepDays, int keepAtLeast, DateTime now)
    {
        if (keepDays < 1) throw new ArgumentOutOfRangeException(nameof(keepDays), "Keep backups for at least 1 day");

        // The newest ones stay whatever their age. If backups stop working, the last good ones must not disappear.
        return AllButNewest(names, database, keepAtLeast, olderThan: now.AddDays(-keepDays));
    }

    /// <summary>Returns everything except the newest ones, with the same care about names.</summary>
    public static List<string> AllButNewest(IEnumerable<string> names, string database, int keep, DateTime? olderThan = null)
    {
        if (keep < 1) throw new ArgumentOutOfRangeException(nameof(keep), "Keep at least 1 backup");

        var pattern = new Regex($@"^{Regex.Escape(SafeName(database))}_(\d{{8}}_\d{{6}}_\d{{3}})\.bak(\.age)?\z", RegexOptions.CultureInvariant);
        var ours = new List<(string Name, DateTime Time)>();
        foreach (var name in names)
        {
            var match = pattern.Match(name);
            if (match.Success && DateTime.TryParseExact(match.Groups[1].Value, TimeFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var time))
            {
                ours.Add((name, time));
            }
        }

        return [.. ours.OrderByDescending(b => b.Time).Skip(keep).Where(b => olderThan is null || b.Time < olderThan).Select(b => b.Name)];
    }
}
