namespace PhoneFiller.Core.Library;

public static class TagReader
{
    /// <summary>Reads tags; on failure falls back to Artist/Album/Title guessed from the folder layout.</summary>
    public static Track Read(FileInfo fi, out bool ok)
    {
        var t = new Track
        {
            Path = fi.FullName,
            Size = fi.Length,
            MTime = fi.LastWriteTimeUtc.Ticks,
            Format = fi.Extension.TrimStart('.').ToUpperInvariant(),
            DateAdded = fi.CreationTimeUtc < fi.LastWriteTimeUtc ? fi.CreationTimeUtc : fi.LastWriteTimeUtc,
        };
        ok = true;
        try
        {
            using var f = TagLib.File.Create(fi.FullName);
            var tag = f.Tag;
            t.Artist = Clean(tag.FirstPerformer) ?? Clean(tag.FirstAlbumArtist) ?? "";
            t.AlbumArtist = Clean(tag.FirstAlbumArtist) ?? "";
            t.Album = Clean(tag.Album) ?? "";
            t.Title = Clean(tag.Title) ?? "";
            t.TrackNo = (int)tag.Track;
            t.Disc = (int)tag.Disc;
            t.Year = (int)tag.Year;
            t.Genre = GenreUtil.Join(tag.Genres ?? []);
            if (f.Properties is { } props)
            {
                t.DurationMs = (int)props.Duration.TotalMilliseconds;
                t.Bitrate = props.AudioBitrate;
            }
        }
        catch (Exception)
        {
            ok = false;
        }
        FillFromPath(t);
        return t;
    }

    private static string? Clean(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    /// <summary>Fills missing fields from ".../Artist/Album/NN - Title.ext".</summary>
    private static void FillFromPath(Track t)
    {
        var dir = new DirectoryInfo(t.Folder);
        if (string.IsNullOrEmpty(t.Title))
            t.Title = PathTags.StripTrackNumber(Path.GetFileNameWithoutExtension(t.Path));
        if (string.IsNullOrEmpty(t.Album) && dir.Exists)
            t.Album = dir.Name;
        if (string.IsNullOrEmpty(t.Artist) && dir.Parent is { } parent)
            t.Artist = parent.Name;
    }
}
