using PocketMusic.Core.Library.Tags;

namespace PocketMusic.Core.Metadata.Enrichment;

/// <summary>
/// Whether a file with new tags has everything the file before it had, so that the one before may be deleted.
/// </summary>
internal static class RewriteProof
{
    /// <summary>
    /// Compares the sound, and every field and picture the edit did not ask to change.
    /// </summary>
    /// <param name="before">
    /// The file before, or <see langword="null"/> when its content is not known.
    /// </param>
    /// <param name="after">
    /// The file with the new tags.
    /// </param>
    /// <param name="edit">
    /// What was asked.
    /// </param>
    /// <param name="container">
    /// The container of both.
    /// </param>
    /// <returns>
    /// What is not proven, or <see langword="null"/> when nothing is lost.
    /// </returns>
    public static string? Missing(AudioContent? before, AudioContent? after, TagEdit edit, ContainerKind? container)
    {
        if (before is null || after is null)
        {
            return "structure";
        }

        if (before.Sound != after.Sound)
        {
            return "sound";
        }

        var asked = Asked(edit);
        var left = after.Fields.Select(f => (f.Key, f.Value)).ToList();
        var front = edit.CoverPath is not null || edit.FormerCover is not null || edit.RemoveCover;
        foreach (var field in before.Fields)
        {
            if (field.Key == TagField.Picture)
            {
                if (edit.Pictures is not null)
                {
                    continue;
                }

                // The front cover alone changes place with the new one; an MP4 has no kinds of pictures, and its first is the front one.
                if (front && (container == ContainerKind.Mp4 || field.Value.StartsWith("3|", StringComparison.Ordinal)))
                {
                    front = false;
                    continue;
                }
            }
            else if (field.Key.StartsWith("v1:", StringComparison.Ordinal))
            {
                // The short tag at the end repeats the beginning of the fields of the full one, which are compared by themselves.
                var name = field.Key[3..];
                if (field.Value.Length == 0 || asked.Contains(name)
                    || before.Fields.Any(full => full.Key == name && full.Value.StartsWith(field.Value, StringComparison.Ordinal)))
                {
                    continue;
                }
            }
            else if (asked.Contains(field.Key))
            {
                continue;
            }

            if (!left.Remove((field.Key, field.Value)))
            {
                return field.Raw ?? field.Key;
            }
        }

        // A picture nobody asked for would hide the one that was there; what else was added takes nothing away.
        return edit.CoverPath is null && !edit.SetsFormerCover && left.Exists(f => f.Key == TagField.Picture) ? TagField.Picture : null;
    }

    private static HashSet<string> Asked(TagEdit edit)
    {
        var asked = new HashSet<string>(StringComparer.Ordinal);
        void Add(bool asks, params string[] keys)
        {
            if (asks)
            {
                asked.UnionWith(keys);
            }
        }

        Add(edit.Title is not null || edit.Clears("title"), "title");
        Add(edit.Artist is not null || edit.Artists is not null || edit.Clears("artist"), "artist");
        Add(edit.Album is not null || edit.Clears("album"), "album");
        Add(edit.AlbumArtist is not null || edit.Clears("albumArtist"), "albumArtist");
        Add(edit.Date is not null || edit.Clears("date"), "date");
        Add(edit.TrackNumber is not null || edit.Clears("track"), "track");
        Add(edit.TrackTotal is not null || edit.Clears("trackTotal"), "trackTotal");
        Add(edit.DiscNumber is not null || edit.Clears("disc"), "disc");
        Add(edit.DiscTotal is not null || edit.Clears("discTotal"), "discTotal");
        Add(edit.Genre is not null || edit.Genres is not null || edit.Clears("genre"), "genre");
        Add(edit.Comment is not null || edit.Clears("comment"), "comment");
        Add(edit.Compilation is not null, "compilation");
        var release = edit.Clears(TagEdit.ReleaseIdentity);
        Add(edit.RecordingMbid is not null || edit.Clears(TagEdit.RecordingIdentity), "x:musicbrainztrackid");
        Add(edit.ReleaseMbid is not null || release, "x:musicbrainzalbumid");
        Add(edit.ReleaseGroupMbid is not null || release, "x:musicbrainzreleasegroupid");
        Add(edit.ReleaseType is not null || release, "x:musicbrainzalbumtype");
        Add(edit.CreditedArtists is { Count: > 0 } || edit.ReplacesArtist, "x:artists");
        Add(edit.CreditedArtists is { Count: > 0 } || edit.ArtistMbid is not null || edit.Clears(TagEdit.ArtistIdentity), "x:musicbrainzartistid");
        Add(edit.CreditedAlbumArtists is { Count: > 0 } || edit.ReplacesAlbumArtist, "x:albumartists");
        Add(edit.CreditedAlbumArtists is { Count: > 0 } || edit.AlbumArtistMbid is not null || edit.Clears(TagEdit.AlbumArtistIdentity), "x:musicbrainzalbumartistid");
        return asked;
    }
}
