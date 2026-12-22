using Microsoft.Data.Sqlite;

namespace PhoneFiller.Core.Storage;

/// <summary>Owns the SQLite file (library index + transfer journal) and its schema.</summary>
public sealed class Database
{
    private readonly string _connectionString;

    public Database(string filePath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(filePath))!);
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = filePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            // Private cache (the default): shared-cache mode would turn WAL's "readers don't block the writer" into
            // table locks, so library loads, scan batches and journal writes would wait on each other.
            Pooling = true,
        }.ToString();
        EnsureSchema();
    }

    public SqliteConnection Open()
    {
        var c = new SqliteConnection(_connectionString);
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "PRAGMA foreign_keys=ON; PRAGMA busy_timeout=5000;";
        cmd.ExecuteNonQuery();
        return c;
    }

    private void EnsureSchema()
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            PRAGMA journal_mode=WAL;
            CREATE TABLE IF NOT EXISTS tracks(
                id INTEGER PRIMARY KEY,
                path TEXT NOT NULL UNIQUE COLLATE NOCASE,
                size INTEGER NOT NULL,
                mtime INTEGER NOT NULL,
                artist TEXT NOT NULL DEFAULT '',
                album_artist TEXT NOT NULL DEFAULT '',
                album TEXT NOT NULL DEFAULT '',
                title TEXT NOT NULL DEFAULT '',
                track_no INTEGER NOT NULL DEFAULT 0,
                disc INTEGER NOT NULL DEFAULT 0,
                year INTEGER NOT NULL DEFAULT 0,
                genre TEXT NOT NULL DEFAULT '',
                duration_ms INTEGER NOT NULL DEFAULT 0,
                bitrate INTEGER NOT NULL DEFAULT 0,
                format TEXT NOT NULL DEFAULT '',
                date_added INTEGER NOT NULL DEFAULT 0);
            -- Made up to v0.6.1 but never used (filtering happens in memory). Not a schema version step, because older
            -- versions still work without them.
            DROP INDEX IF EXISTS ix_tracks_artist;
            DROP INDEX IF EXISTS ix_tracks_album_artist;
            DROP INDEX IF EXISTS ix_tracks_genre;

            CREATE TABLE IF NOT EXISTS jobs(
                id INTEGER PRIMARY KEY,
                device_id TEXT NOT NULL,
                target_root TEXT NOT NULL,
                created INTEGER NOT NULL,
                status INTEGER NOT NULL,
                clear_target_pending INTEGER NOT NULL DEFAULT 0,
                seed INTEGER NOT NULL DEFAULT 0);
            CREATE TABLE IF NOT EXISTS job_items(
                id INTEGER PRIMARY KEY,
                job_id INTEGER NOT NULL REFERENCES jobs(id) ON DELETE CASCADE,
                seq INTEGER NOT NULL,
                local_path TEXT NOT NULL,
                remote_path TEXT NOT NULL,
                size INTEGER NOT NULL,
                status INTEGER NOT NULL DEFAULT 0,
                error TEXT);
            CREATE INDEX IF NOT EXISTS ix_job_items_job ON job_items(job_id, seq);
            """;
        cmd.ExecuteNonQuery();
        Migrate(c);
    }

    /// <summary>The schema this code expects (PRAGMA user_version). Version 1 is the layout created above.</summary>
    public const int SchemaVersion = 1;

    /// <summary>
    /// Steps an older database up to <see cref="SchemaVersion"/>, one version at a time. Databases from before
    /// versioning (0) already have the version 1 layout, because the tables above are created if missing.
    /// </summary>
    private static void Migrate(SqliteConnection c)
    {
        using var get = c.CreateCommand();
        get.CommandText = "PRAGMA user_version;";
        var version = Convert.ToInt32(get.ExecuteScalar());
        if (version > SchemaVersion)
            throw new InvalidOperationException(
                $"The library database was written by a newer Phone Filler (schema {version}, this version knows {SchemaVersion}).");
        if (version == SchemaVersion) return;
        // Future steps go here: if (version < 2) { ALTER TABLE …; } and so on.
        using var set = c.CreateCommand();
        set.CommandText = $"PRAGMA user_version = {SchemaVersion};";
        set.ExecuteNonQuery();
    }
}
