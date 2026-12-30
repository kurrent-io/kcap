using Microsoft.Data.Sqlite;

namespace Capacitor.Cli.Sqlite.History;

static class SqliteCommands {
    public static int Execute(this SqliteConnection connection, string sql, params ReadOnlySpan<(string Name, object Value)> parameters) {
        using var command = connection.Command(sql, parameters);

        return command.ExecuteNonQuery();
    }

    public static object? Scalar(this SqliteConnection connection, string sql, params ReadOnlySpan<(string Name, object Value)> parameters) {
        using var command = connection.Command(sql, parameters);

        return command.ExecuteScalar() is { } value and not DBNull ? value : null;
    }

    public static SqliteCommand Command(this SqliteConnection connection, string sql, params ReadOnlySpan<(string Name, object Value)> parameters) {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);

        return command;
    }
}
