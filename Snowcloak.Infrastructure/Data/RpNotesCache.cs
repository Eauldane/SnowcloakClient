using Microsoft.Data.Sqlite;
using System.Text.Json;

namespace Snowcloak.Infrastructure.Data;

public sealed class RpNotesCache
{
    private readonly string _connection;
    private readonly string _path;
    private bool _recoveryCopied;
    public RpNotesCache(string directory)
    {
        Directory.CreateDirectory(directory);
        _path = Path.Combine(directory, "DetailedNotes.sqlite");
        _connection = new SqliteConnectionStringBuilder { DataSource = _path,
            Pooling = false }.ToString();
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "PRAGMA user_version;";
        var version = Convert.ToInt32(cmd.ExecuteScalar());
        if (version > 1) throw new InvalidDataException("Detailed notes cache requires a newer client.");
        cmd.CommandText = "CREATE TABLE IF NOT EXISTS notes_state (scope TEXT NOT NULL, key TEXT NOT NULL, value TEXT NOT NULL, PRIMARY KEY(scope,key)); PRAGMA user_version=1;";
        cmd.ExecuteNonQuery();
    }
    private SqliteConnection Open()
    {
        var db = new SqliteConnection(_connection); db.Open();
        using var cmd = db.CreateCommand(); cmd.CommandText = "PRAGMA synchronous=FULL; PRAGMA busy_timeout=5000;"; cmd.ExecuteNonQuery();
        return db;
    }
    public Dictionary<string, T> Read<T>(string scope)
    {
        try {
        using var db = Open(); using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT key,value FROM notes_state WHERE scope=$scope;";
        cmd.Parameters.AddWithValue("$scope", scope);
        using var reader = cmd.ExecuteReader();
        var values = new Dictionary<string, T>(StringComparer.Ordinal);
        while (reader.Read()) values.Add(reader.GetString(0), JsonSerializer.Deserialize<T>(reader.GetString(1))
            ?? throw new InvalidDataException("Invalid detailed notes cache."));
        return values;
        } catch (Exception error) when (error is JsonException or InvalidDataException) {
            if (!_recoveryCopied) {
                File.Copy(_path, _path + ".recovery-" + Guid.NewGuid().ToString("N"));
                _recoveryCopied = true;
            }
            throw new InvalidDataException("Detailed notes cache unreadable; a recovery copy was kept.", error);
        }
    }
    public string[] Scopes()
    {
        using var db = Open(); using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT DISTINCT scope FROM notes_state ORDER BY scope;";
        using var reader = cmd.ExecuteReader(); var result = new List<string>();
        while (reader.Read()) result.Add(reader.GetString(0));
        return result.ToArray();
    }
    public void Save<T>(string scope, string key, T value)
        => SaveBatch(scope, [KeyValuePair.Create(key, value)]);
    public void SaveBatch<T>(string scope, IEnumerable<KeyValuePair<string, T>> values)
    {
        var serialized = values.ToDictionary(value => value.Key, value => JsonSerializer.Serialize(value.Value), StringComparer.Ordinal);
        if (serialized.Count == 0) return;
        using var db = Open();
        using (var read = db.CreateCommand())
        {
            read.CommandText = "SELECT key,value FROM notes_state WHERE scope=$scope;";
            read.Parameters.AddWithValue("$scope", scope);
            if (serialized.Count == 1)
            {
                read.CommandText = "SELECT key,value FROM notes_state WHERE scope=$scope AND key=$key;";
                read.Parameters.AddWithValue("$key", serialized.Keys.Single());
            }
            using var reader = read.ExecuteReader();
            while (reader.Read())
            {
                var key = reader.GetString(0);
                if (serialized.TryGetValue(key, out var value) && string.Equals(value, reader.GetString(1), StringComparison.Ordinal))
                    serialized.Remove(key);
            }
        }
        if (serialized.Count == 0) return;
        using var transaction = db.BeginTransaction(); using var cmd = db.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = "INSERT INTO notes_state(scope,key,value) VALUES($scope,$key,$value) ON CONFLICT(scope,key) DO UPDATE SET value=excluded.value WHERE notes_state.value <> excluded.value;";
        cmd.Parameters.AddWithValue("$scope", scope);
        var keyParameter = cmd.Parameters.Add("$key", SqliteType.Text);
        var valueParameter = cmd.Parameters.Add("$value", SqliteType.Text);
        foreach (var value in serialized)
        {
            keyParameter.Value = value.Key; valueParameter.Value = value.Value;
            cmd.ExecuteNonQuery();
        }
        transaction.Commit();
    }
    public void Delete(string scope)
    {
        using var db = Open(); using var cmd = db.CreateCommand();
        cmd.CommandText = "DELETE FROM notes_state WHERE scope=$scope;"; cmd.Parameters.AddWithValue("$scope", scope); cmd.ExecuteNonQuery();
    }
}
