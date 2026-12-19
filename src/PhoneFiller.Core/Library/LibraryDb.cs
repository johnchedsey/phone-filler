using PhoneFiller.Core.Storage;

namespace PhoneFiller.Core.Library;

public sealed class LibraryDb(Database db)
{
    public List<Track> LoadAll()
    {
        using var c = db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            SELECT id, path, size, mtime, artist, album_artist, album, title, track_no, disc, year,
                   genre, duration_ms, bitrate, format, date_added FROM tracks
            """;
        using var r = cmd.ExecuteReader();
        var list = new List<Track>();
        while (r.Read())
        {
            list.Add(new Track
            {
                Id = r.GetInt64(0),
                Path = r.GetString(1),
                Size = r.GetInt64(2),
                MTime = r.GetInt64(3),
                Artist = r.GetString(4),
                AlbumArtist = r.GetString(5),
                Album = r.GetString(6),
                Title = r.GetString(7),
                TrackNo = r.GetInt32(8),
                Disc = r.GetInt32(9),
                Year = r.GetInt32(10),
                Genre = r.GetString(11),
                DurationMs = r.GetInt32(12),
                Bitrate = r.GetInt32(13),
                Format = r.GetString(14),
                DateAdded = new DateTime(r.GetInt64(15), DateTimeKind.Utc),
            });
        }
        return list;
    }

    /// <summary>path → (size, mtime) for incremental scanning.</summary>
    public Dictionary<string, (long Size, long MTime)> LoadStamps()
    {
        using var c = db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT path, size, mtime FROM tracks";
        using var r = cmd.ExecuteReader();
        var d = new Dictionary<string, (long, long)>(StringComparer.OrdinalIgnoreCase);
        while (r.Read()) d[r.GetString(0)] = (r.GetInt64(1), r.GetInt64(2));
        return d;
    }

    public (long Size, long MTime)? GetStamp(string path)
    {
        using var c = db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT size, mtime FROM tracks WHERE path = $p";
        cmd.Parameters.AddWithValue("$p", path);
        using var r = cmd.ExecuteReader();
        return r.Read() ? (r.GetInt64(0), r.GetInt64(1)) : null;
    }

    /// <summary>
    /// Stamps of all tracks below a folder. Uses a range on the (NOCASE) path index instead of LIKE,
    /// because '_' and '%' are common in file names: everything starting with "folder\" sorts
    /// between "folder\" and "folder]" (']' is the character after '\').
    /// </summary>
    public Dictionary<string, (long Size, long MTime)> LoadStampsUnder(string folder)
    {
        var f = folder.TrimEnd('\\', '/');
        using var c = db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT path, size, mtime FROM tracks WHERE path >= $lo AND path < $hi";
        cmd.Parameters.AddWithValue("$lo", f + "\\");
        cmd.Parameters.AddWithValue("$hi", f + "]");
        using var r = cmd.ExecuteReader();
        var d = new Dictionary<string, (long, long)>(StringComparer.OrdinalIgnoreCase);
        while (r.Read()) d[r.GetString(0)] = (r.GetInt64(1), r.GetInt64(2));
        return d;
    }

    public void Upsert(IEnumerable<Track> tracks)
    {
        using var c = db.Open();
        using var tx = c.BeginTransaction();
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO tracks(path, size, mtime, artist, album_artist, album, title, track_no, disc, year,
                               genre, duration_ms, bitrate, format, date_added)
            VALUES($path, $size, $mtime, $artist, $aa, $album, $title, $tn, $disc, $year, $genre, $dur, $br, $fmt, $added)
            ON CONFLICT(path) DO UPDATE SET
                size=excluded.size, mtime=excluded.mtime, artist=excluded.artist, album_artist=excluded.album_artist,
                album=excluded.album, title=excluded.title, track_no=excluded.track_no, disc=excluded.disc,
                year=excluded.year, genre=excluded.genre, duration_ms=excluded.duration_ms,
                bitrate=excluded.bitrate, format=excluded.format
            """;
        var p = new[] { "$path", "$size", "$mtime", "$artist", "$aa", "$album", "$title", "$tn", "$disc", "$year", "$genre", "$dur", "$br", "$fmt", "$added" }
            .Select(n => { var prm = cmd.CreateParameter(); prm.ParameterName = n; cmd.Parameters.Add(prm); return prm; }).ToArray();
        foreach (var t in tracks)
        {
            p[0].Value = t.Path; p[1].Value = t.Size; p[2].Value = t.MTime; p[3].Value = t.Artist;
            p[4].Value = t.AlbumArtist; p[5].Value = t.Album; p[6].Value = t.Title; p[7].Value = t.TrackNo;
            p[8].Value = t.Disc; p[9].Value = t.Year; p[10].Value = t.Genre; p[11].Value = t.DurationMs;
            p[12].Value = t.Bitrate; p[13].Value = t.Format; p[14].Value = t.DateAdded.Ticks;
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    public void Delete(IEnumerable<string> paths)
    {
        using var c = db.Open();
        using var tx = c.BeginTransaction();
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "DELETE FROM tracks WHERE path=$p";
        var p = cmd.Parameters.Add("$p", Microsoft.Data.Sqlite.SqliteType.Text);
        foreach (var path in paths) { p.Value = path; cmd.ExecuteNonQuery(); }
        tx.Commit();
    }
}
