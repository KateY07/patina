using MySqlConnector;

namespace Tldb;

/// <summary>数据库连接。每次打开连接都把会话时区设为 UTC（契约 11）。</summary>
public sealed class Db(string connectionString)
{
    public async Task<MySqlConnection> OpenAsync()
    {
        var conn = new MySqlConnection(connectionString);
        await conn.OpenAsync();
        await using var cmd = new MySqlCommand("SET time_zone = '+00:00'", conn);
        await cmd.ExecuteNonQueryAsync();
        return conn;
    }
}

public static class DbExtensions
{
    public static MySqlCommand Sql(this MySqlConnection conn, string sql, params (string Name, object? Value)[] args) =>
        Build(new MySqlCommand(sql, conn), args);

    public static MySqlCommand Sql(this MySqlTransaction tx, string sql, params (string Name, object? Value)[] args) =>
        Build(new MySqlCommand(sql, tx.Connection, tx), args);

    static MySqlCommand Build(MySqlCommand cmd, (string Name, object? Value)[] args)
    {
        foreach (var (name, value) in args)
            cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return cmd;
    }

    public static string? GetStringOrNull(this MySqlDataReader r, int i) => r.IsDBNull(i) ? null : r.GetString(i);

    /// <summary>DATETIME 列以 UTC 存储，读出时标记为 UTC。</summary>
    public static DateTime GetUtc(this MySqlDataReader r, int i) => DateTime.SpecifyKind(r.GetDateTime(i), DateTimeKind.Utc);

    public static bool IsDuplicateKey(this MySqlException ex, string keyName) =>
        ex.ErrorCode == MySqlErrorCode.DuplicateKeyEntry && ex.Message.Contains(keyName, StringComparison.Ordinal);
}
