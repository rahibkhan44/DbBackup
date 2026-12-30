using Microsoft.Data.SqlClient;

namespace DbBackup;

internal static class Sql
{
    /// <summary>Quotes a text value.</summary>
    public static string Text(string value) => $"N'{value.Replace("'", "''")}'";

    /// <summary>Quotes a database name.</summary>
    public static string Name(string value) => $"[{value.Replace("]", "]]")}]";

    /// <summary>A command without a time limit, because a big restore can take hours.</summary>
    public static SqlCommand Command(SqlConnection connection, string text) => new(text, connection) { CommandTimeout = 0 };

    public static async Task RunAsync(SqlConnection connection, string text, CancellationToken cancellationToken)
    {
        using var command = Command(connection, text);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
}
