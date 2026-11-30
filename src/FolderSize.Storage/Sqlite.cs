// SPDX-License-Identifier: GPL-3.0-or-later

using System.Globalization;
using Microsoft.Data.Sqlite;

namespace FolderSize.Storage;

/// <summary>Connection settings shared by every index database.</summary>
internal static class Sqlite
{
    /// <summary>
    /// Opens a connection with the index settings: WAL journal, <c>synchronous = FULL</c> so
    /// a committed transaction survives a crash of the process and, as far as the storage
    /// honours flushes, of the machine; in-memory temporary storage. Pooling is off, so
    /// closing the connection releases the file at once (needed before a publish).
    /// </summary>
    /// <param name="path">The database file.</param>
    /// <param name="mode">Open mode.</param>
    /// <returns>An open connection.</returns>
    public static SqliteConnection Open(string path, SqliteOpenMode mode)
    {
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = mode,
            Pooling = false,
        };
        var connection = new SqliteConnection(builder.ToString());
        connection.Open();
        Execute(connection, "PRAGMA journal_mode = WAL; PRAGMA synchronous = FULL; PRAGMA temp_store = MEMORY; PRAGMA cache_size = -65536;");
        return connection;
    }

    /// <summary>Runs SQL that returns no rows.</summary>
    /// <param name="connection">The connection.</param>
    /// <param name="sql">Constant SQL text; never built from data.</param>
    public static void Execute(SqliteConnection connection, string sql)
    {
        using SqliteCommand command = connection.CreateCommand();
#pragma warning disable CA2100 // The text is always a compile-time constant from Schema or this assembly.
        command.CommandText = sql;
#pragma warning restore CA2100
        command.ExecuteNonQuery();
    }

    /// <summary>Reads one meta value, or null.</summary>
    /// <param name="connection">The connection.</param>
    /// <param name="key">The key.</param>
    /// <returns>The value or null.</returns>
    public static string? GetMeta(SqliteConnection connection, string key)
    {
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "SELECT value FROM meta WHERE key = $key";
        command.Parameters.AddWithValue("$key", key);
        return command.ExecuteScalar() as string;
    }

    /// <summary>Writes one meta value.</summary>
    /// <param name="connection">The connection.</param>
    /// <param name="key">The key.</param>
    /// <param name="value">The value.</param>
    /// <param name="transaction">The transaction, if any.</param>
    public static void SetMeta(SqliteConnection connection, string key, string value, SqliteTransaction? transaction = null)
    {
        using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "INSERT INTO meta (key, value) VALUES ($key, $value) ON CONFLICT (key) DO UPDATE SET value = excluded.value";
        command.Parameters.AddWithValue("$key", key);
        command.Parameters.AddWithValue("$value", value);
        command.ExecuteNonQuery();
    }

    /// <summary>Invariant-culture text of a number.</summary>
    /// <param name="value">The number.</param>
    /// <returns>Its text.</returns>
    public static string Text(long value) => value.ToString(CultureInfo.InvariantCulture);
}
