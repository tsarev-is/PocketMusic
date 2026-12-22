using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;

namespace PocketMusic.Core.Library.Data;

/// <summary>
/// Short helpers over <see cref="SqliteCommand"/> for hand-written SQL.
/// </summary>
internal static class Sql
{
    // json_each keeps the order of the IDs and does not run into SQLite's bound parameter limit.
    internal static string IdArray(IEnumerable<long> ids) => JsonSerializer.Serialize(ids.ToArray(), SqlJson.Default.Int64Array);

    // Home uses the same artwork for a track on a list, in artist radio and in «Продолжить».
    internal const string HomeCover = "coalesce(r.artwork_id, f.artwork_id, f.folder_artwork_id)";

    private const int MaxBoundValues = 500;

    public static int Execute(this SqliteConnection connection, string sql, params (string Name, object? Value)[] parameters)
    {
        using var command = Create(connection, sql, parameters);
        return command.ExecuteNonQuery();
    }

    public static T? Scalar<T>(this SqliteConnection connection, string sql, params (string Name, object? Value)[] parameters)
    {
        using var command = Create(connection, sql, parameters);
        var value = command.ExecuteScalar();
        if (value is null or DBNull)
        {
            return default;
        }

        var type = Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T);
        return (T)Convert.ChangeType(value, type, System.Globalization.CultureInfo.InvariantCulture);
    }

    public static List<T> Query<T>(this SqliteConnection connection, string sql, Func<SqliteDataReader, T> map, params (string Name, object? Value)[] parameters)
    {
        using var command = Create(connection, sql, parameters);
        using var reader = command.ExecuteReader();
        var result = new List<T>();
        while (reader.Read())
        {
            result.Add(map(reader));
        }

        return result;
    }

    public static long Insert(this SqliteConnection connection, string sql, params (string Name, object? Value)[] parameters)
    {
        using var command = Create(connection, sql + "; SELECT last_insert_rowid();", parameters);
        return (long)command.ExecuteScalar()!;
    }

    public static string? GetStringOrNull(this SqliteDataReader reader, int ordinal)
    {
        return reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);
    }

    public static long? GetInt64OrNull(this SqliteDataReader reader, int ordinal)
    {
        return reader.IsDBNull(ordinal) ? null : reader.GetInt64(ordinal);
    }

    public static int? GetInt32OrNull(this SqliteDataReader reader, int ordinal)
    {
        return reader.IsDBNull(ordinal) ? null : reader.GetInt32(ordinal);
    }

    public static double? GetDoubleOrNull(this SqliteDataReader reader, int ordinal)
    {
        return reader.IsDBNull(ordinal) ? null : reader.GetDouble(ordinal);
    }

    /// <summary>
    /// <c>(@p0, @p1, ...)</c> for an <c>IN</c> list, with the matching parameters. A long list goes as one JSON parameter: a statement takes a
    /// limited number of parameters, and binding them by name costs the square of their number.
    /// </summary>
    public static (string List, (string Name, object? Value)[] Parameters) InList<T>(IReadOnlyList<T> values, string prefix = "p")
    {
        if (values.Count > MaxBoundValues)
        {
            var json = values switch
            {
                IEnumerable<long> ids => IdArray(ids),
                IEnumerable<string> texts => JsonSerializer.Serialize(texts.ToArray(), SqlJson.Default.StringArray),
                _ => null,
            };
            if (json is not null)
            {
                return ($"(SELECT value FROM json_each(@{prefix}0))", [($"@{prefix}0", json)]);
            }
        }

        var names = new string[values.Count];
        var parameters = new (string, object?)[values.Count];
        for (var i = 0; i < values.Count; i++)
        {
            names[i] = $"@{prefix}{i}";
            parameters[i] = (names[i], values[i]);
        }

        return ("(" + string.Join(", ", names) + ")", parameters);
    }

    private static SqliteCommand Create(SqliteConnection connection, string sql, (string Name, object? Value)[] parameters)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        }

        return command;
    }
}

[JsonSerializable(typeof(long[]))]
[JsonSerializable(typeof(string[]))]
internal partial class SqlJson : JsonSerializerContext;
