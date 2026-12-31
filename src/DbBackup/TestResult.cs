namespace DbBackup;

/// <summary>What the test showed.</summary>
public enum TestStatus
{
    /// <summary>The test could not be finished, so nothing is known about the backup. See <see cref="TestResult.Problem"/>.</summary>
    NotTested,

    /// <summary>The backup was restored and no damage was found.</summary>
    Works,

    /// <summary>The backup is damaged or is not a backup.</summary>
    Broken,
}

/// <summary>A table in the restored copy.</summary>
public sealed class TableRows
{
    internal TableRows(string name, long rows)
    {
        Name = name;
        Rows = rows;
    }

    /// <summary>Schema and name, such as <c>dbo.Orders</c>.</summary>
    public string Name { get; }

    /// <summary>Number of rows.</summary>
    public long Rows { get; }
}

/// <summary>The result of restoring a backup.</summary>
public sealed class TestResult
{
    /// <summary>What the test showed.</summary>
    public TestStatus Status { get; internal set; }

    /// <summary>True only if the backup was restored and no damage was found.</summary>
    public bool Works => Status == TestStatus.Works;

    /// <summary>What went wrong, in plain words. Null when the backup works.</summary>
    public string? Problem { get; internal set; }

    /// <summary>
    /// Set when the backup works, but the database has a setting that can hide some damage. Normally null.
    /// </summary>
    public string? Warning { get; internal set; }

    /// <summary>SQL Server's own messages, for whoever has to fix it.</summary>
    public string? Details { get; internal set; }

    /// <summary>The database inside the backup.</summary>
    public string? Database { get; internal set; }

    /// <summary>
    /// When the backup was made, by the clock of the computer that made it.
    /// A backup can work and still be too old, so check this too.
    /// </summary>
    public DateTime? BackedUpAt { get; internal set; }

    /// <summary>The tables found in the restored copy. Empty unless the backup works.</summary>
    public IReadOnlyList<TableRows> Tables { get; internal set; } = [];

    /// <summary>How long the test took. A real restore takes about this long or more.</summary>
    public TimeSpan Took { get; internal set; }

    /// <summary>The temporary database, if it could not be deleted. Delete it yourself. Normally null.</summary>
    public string? LeftBehind { get; internal set; }

    /// <summary>One line that says it all.</summary>
    public override string ToString() => Status switch
    {
        TestStatus.Works => $"Works: {Database}, backed up {BackedUpAt:yyyy-MM-dd HH:mm}, {Tables.Count} tables, {Tables.Sum(t => t.Rows)} rows{(Warning is null ? "" : $". Warning: {Warning}")}",
        TestStatus.Broken => $"Broken: {Problem}",
        _ => $"Not tested: {Problem}",
    };
}
