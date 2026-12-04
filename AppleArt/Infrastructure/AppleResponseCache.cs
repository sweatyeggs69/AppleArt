using System;
using System.Text.Json;

namespace AnimatedArtworks.Infrastructure;

// Apple answers kept in the database, so restarts and other Cloudflare data centers don't ask Apple again.
// Only Found and NoMatch are stored; past their recheck time they are still returned as stale, for when Apple fails.
public sealed class AppleResponseCache(SqliteDatabase database)
{
    public bool TryGet<T>(string key, TimeSpan foundTtl, TimeSpan noMatchTtl,
        out StaticArtworkLookupStatus status, out T? value, out bool isStale) where T : class
    {
        status = default;
        value = null;
        isStale = false;

        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT status, value_json, last_fetched FROM apple_responses WHERE key = $key";
        command.Parameters.AddWithValue("$key", key);

        using var reader = command.ExecuteReader();
        if (!reader.Read())
        {
            return false;
        }

        status = (StaticArtworkLookupStatus)reader.GetInt32(0);
        DateTime lastFetched = SqliteDatabase.FromUnixMilliseconds(reader.GetInt64(2));
        if (status == StaticArtworkLookupStatus.Found)
        {
            value = reader.IsDBNull(1) ? null : JsonSerializer.Deserialize<T>(reader.GetString(1));
            if (value is null)
            {
                return false;
            }
        }
        else if (status != StaticArtworkLookupStatus.NoMatch)
        {
            return false;
        }

        isStale = DateTime.UtcNow - lastFetched >= (status == StaticArtworkLookupStatus.Found ? foundTtl : noMatchTtl);
        return true;
    }

    public void Save<T>(string key, StaticArtworkLookupStatus status, T? value) where T : class
    {
        if (status is not (StaticArtworkLookupStatus.Found or StaticArtworkLookupStatus.NoMatch)
            || (status == StaticArtworkLookupStatus.Found && value is null))
        {
            return;
        }

        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO apple_responses (key, status, value_json, last_fetched)
            VALUES ($key, $status, $value, $lastFetched)
            ON CONFLICT(key) DO UPDATE SET status = excluded.status, value_json = excluded.value_json, last_fetched = excluded.last_fetched
            """;
        command.Parameters.AddWithValue("$key", key);
        command.Parameters.AddWithValue("$status", (int)status);
        command.Parameters.AddWithValue("$value", status == StaticArtworkLookupStatus.Found ? JsonSerializer.Serialize(value) : DBNull.Value);
        command.Parameters.AddWithValue("$lastFetched", SqliteDatabase.ToUnixMilliseconds(DateTime.UtcNow));
        command.ExecuteNonQuery();
    }
}
