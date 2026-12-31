using Microsoft.Data.SqlClient;

namespace DbBackup;

/// <summary>Turns SQL Server error numbers into plain words.</summary>
internal static class SqlProblem
{
    public const string Incomplete = "The backup file is damaged or incomplete";

    public static string WhenBackingUp(SqlException e, string database, string folder) => NeverConnected(e)
        ? "Cannot connect to SQL Server. Check the server name, and that SQL Server is running"
        : FirstMatch(e, number => number switch
    {
        4060 or 911 => $"SQL Server cannot open the database {database}. Check its name, and that this login may use it",
        18456 => "SQL Server refused the login. Check the user name and password",
        3201 => $"SQL Server cannot write to {folder}. The folder must exist on the SQL Server computer, and the SQL Server service needs permission to write there",
        262 or 916 => "This login is not allowed to back up the database. It needs the db_backupoperator role",
        3202 or 112 => $"Writing to {folder} failed. The disk may be full or disconnected",
        3043 or 824 => "The database itself is damaged, so SQL Server stopped the backup. Run DBCC CHECKDB on it",
        _ => null,
    }) ?? $"The backup failed: {e.Message}";

    public static (TestStatus Status, string Problem) WhenTesting(SqlException e, string path)
    {
        if (NeverConnected(e))
        {
            return (TestStatus.NotTested, "Cannot connect to the test server. Check the server name, and that SQL Server is running");
        }

        // Reasons that say nothing about the backup come first, so a good backup is never called broken.
        var notTested = FirstMatch(e, number => number switch
        {
            3201 => $"The test server cannot open {path}. Check that the file exists and that the test server may read it",
            3169 => "This backup is from a newer SQL Server than the test server. Use a test server of the same version or newer",
            33111 => "This backup is encrypted. Install its certificate on the test server first. You will need the same certificate in a real emergency",
            3257 or 1105 or 5149 => "The test server does not have enough free disk space",
            1827 => "The database is too big for this edition of SQL Server. Express and LocalDB have a size limit",
            18456 => "The test server refused the login. Check the user name and password",
            262 or 3110 => "This login is not allowed to restore databases on the test server. It needs the dbcreator role",
            _ => null,
        });
        if (notTested is not null) return (TestStatus.NotTested, notTested);

        var broken = FirstMatch(e, number => number switch
        {
            3254 => "This file is empty or is not a SQL Server backup",
            3241 => "This file is not a SQL Server backup, or its beginning is damaged",
            3183 or 3189 or 3203 or 3242 or 3243 or 3270 or 3456 => Incomplete,
            // DBCC CHECKDB reports damage with the numbers 8900 to 8999 and 2500 to 2599.
            823 or 824 or 825 or (>= 8900 and < 9000) or (>= 2500 and < 2600) => "The backup can be restored, but the data inside is damaged",
            _ => null,
        });
        return broken is not null ? (TestStatus.Broken, broken) : (TestStatus.NotTested, $"The test failed: {e.Message}");
    }

    /// <summary>The first few messages. Heavy damage can produce hundreds.</summary>
    public static string Details(SqlException e) =>
        string.Join(Environment.NewLine, e.Errors.Cast<SqlError>().Take(10).Select(error => $"{error.Number}: {error.Message}"));

    // SqlClient only gives the error an ID when there was a connection.
    private static bool NeverConnected(SqlException e) => e.ClientConnectionId == Guid.Empty;

    private static string? FirstMatch(SqlException e, Func<int, string?> explain) =>
        e.Errors.Cast<SqlError>().Select(error => explain(error.Number)).FirstOrDefault(text => text is not null);
}
