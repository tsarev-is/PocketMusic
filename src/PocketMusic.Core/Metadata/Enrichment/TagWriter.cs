using ATL;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Library.Tags;
using PocketMusic.Core.Platform;

namespace PocketMusic.Core.Metadata.Enrichment;

/// <summary>
/// The tags of a file cannot be written: writing tags is unsafe for the container (WebM), or the write was refused. The file is left as
/// it is and retrying does not help.
/// </summary>
public sealed class TagsNotWritableException : Exception
{
    /// <summary>
    /// Creates the exception.
    /// </summary>
    /// <param name="message">
    /// Why.
    /// </param>
    /// <param name="inner">
    /// The failure of the library.
    /// </param>
    public TagsNotWritableException(string message, Exception? inner = null)
        : base(message, inner)
    {
    }
}

/// <summary>
/// Writes the found tags and MBIDs into an audio file with ATL.
/// </summary>
public sealed class TagWriter(ILogger<TagWriter> logger, Platform.IPublishFileSystem files)
{
    /// <summary>
    /// Tells whether tags can be written into a container: editing WebM tags can corrupt seek references.
    /// </summary>
    /// <param name="container">
    /// The container of the file.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when the container can be written.
    /// </returns>
    public static bool CanWrite(ContainerKind? container) => container is not (null or ContainerKind.WebM);

    /// <summary>
    /// Writes the edit into the file.
    /// </summary>
    /// <param name="path">
    /// The file; the caller works on a copy, so that a failure never touches the file that plays.
    /// </param>
    /// <param name="edit">
    /// The tags.
    /// </param>
    /// <param name="name">
    /// The name the file has in the library, when <paramref name="path"/> is a hidden copy whose extension says nothing about the container.
    /// </param>
    /// <exception cref="TagsNotWritableException">
    /// The container cannot be written.
    /// </exception>
    public void Write(string path, TagEdit edit, string? name = null)
    {
        try
        {
            using var stream = files.OpenWrite(path, truncate: false);
            var sniff = ContainerSniffer.Sniff(stream);
            if (sniff.Status == SniffStatus.Unreadable)
                throw new IOException("The kind of the file could not be read.");
            if (!CanWrite(sniff.Container))
                throw new TagsNotWritableException("The container cannot be written.");
            stream.Position = 0;
            var yearOnly = sniff.Container == ContainerKind.Mp3 && Id3Probe.Probe(stream).DateHasDay != true;
            stream.Position = 0;
            var track = new Track(stream, sniff.MimeType);
            if (yearOnly && track.Year is > 0 and var known)
            {
                // ATL fills a year in as January 1 and would save the MP3 with that day.
                track.Year = known;
            }

            if (edit.Title is { Length: > 0 } title)
            {
                track.Title = title;
            }

            if (edit.Artist is { Length: > 0 } artist)
            {
                track.Artist = artist;
            }

            if (edit.Album is { Length: > 0 } album)
            {
                track.Album = album;
            }

            if (edit.AlbumArtist is { Length: > 0 } albumArtist)
            {
                track.AlbumArtist = albumArtist;
            }

            if (edit.Date is { Length: > 0 } date)
            {
                if (DateTime.TryParseExact(date, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var day))
                {
                    track.Date = day;
                }
                else if (edit.Year is { } year)
                {
                    track.Year = year;
                }
            }

            if (edit.TrackNumber is { } number)
            {
                track.TrackNumber = number;
            }

            if (edit.DiscNumber is { } disc)
            {
                track.DiscNumber = disc;
            }

            if (edit.DiscTotal is { } total)
            {
                track.DiscTotal = total;
            }

            if (edit.TrackTotal is { } tracks)
            {
                track.TrackTotal = tracks;
            }

            if (edit.Artists is { Count: > 0 } artists)
            {
                track.Artist = string.Join(global::ATL.Settings.DisplayValueSeparator, artists);
            }

            if (edit.Genres is { Count: > 0 } genres)
            {
                track.Genre = string.Join(global::ATL.Settings.DisplayValueSeparator, genres);
            }
            else if (edit.Genre is { Length: > 0 } genre)
            {
                track.Genre = genre;
            }

            if (edit.Comment is { Length: > 0 } comment)
            {
                track.Comment = comment;
            }

            if (edit.Pictures is { } pictures)
            {
                for (var i = track.EmbeddedPictures.Count - 1; i >= 0; i--)
                {
                    track.EmbeddedPictures.RemoveAt(i);
                }

                foreach (var saved in pictures)
                {
                    track.EmbeddedPictures.Add(PictureInfo.fromBinaryData(files.ReadBytes(saved), PictureTypeOf(saved)));
                }
            }
            else if (edit.RemoveCover)
            {
                FrontCover.Put(track.EmbeddedPictures, sniff.Container, null);
            }
            else if (edit.FormerCover is { } former)
            {
                FrontCover.Put(track.EmbeddedPictures, sniff.Container, FrontCover.Restore(former, files.ReadBytes(former.Path)));
            }
            else if (edit.CoverPath is { } coverPath)
            {
                FrontCover.Put(track.EmbeddedPictures, sniff.Container, PictureInfo.fromBinaryData(files.ReadBytes(coverPath), PictureInfo.PIC_TYPE.Front));
            }

            foreach (var field in edit.Clear ?? [])
            {
                switch (field)
                {
                    case "title": track.Title = string.Empty; break;
                    case "artist": track.Artist = string.Empty; break;
                    case "album": track.Album = string.Empty; break;
                    case "albumArtist": track.AlbumArtist = string.Empty; break;
                    case "genre": track.Genre = string.Empty; break;
                    case "date": track.Date = null; track.Year = null; break;
                    // ATL keeps the number of the file when it is given null.
                    case "track": track.TrackNumber = 0; break;
                    case "disc": track.DiscNumber = 0; break;
                    case "discTotal": track.DiscTotal = 0; break;
                    case "trackTotal": track.TrackTotal = 0; break;
                    case "comment": track.Comment = string.Empty; break;
                }
            }

            var keys = Keys.For(sniff.Container);
            if (edit.Clears(TagEdit.RecordingIdentity))
            {
                Remove(track, keys.Recording);
            }

            if (edit.Clears(TagEdit.ReleaseIdentity))
            {
                Remove(track, keys.Release);
                Remove(track, keys.ReleaseGroup);
                Remove(track, keys.ReleaseType);
            }

            if (edit.Compilation is { } compilation)
            {
                foreach (var key in CompilationKeys)
                {
                    Remove(track, key);
                }

                Set(track, keys.Compilation, compilation ? "1" : null);
            }

            Set(track, keys.Recording, edit.RecordingMbid);
            Set(track, keys.Release, edit.ReleaseMbid);
            Set(track, keys.ReleaseGroup, edit.ReleaseGroupMbid);
            SetArtists(track, keys.Artist, "ARTISTS", edit.ArtistMbid, edit.CreditedArtists, edit.ReplacesArtist, edit.Clears(TagEdit.ArtistIdentity));
            SetArtists(track, keys.AlbumArtist, "ALBUMARTISTS", edit.AlbumArtistMbid, edit.CreditedAlbumArtists, edit.ReplacesAlbumArtist, edit.Clears(TagEdit.AlbumArtistIdentity));
            Set(track, keys.ReleaseType, edit.ReleaseType);
            if (!track.Save())
            {
                // A refusal of a container that was recognised as writable is a failure of this try (a full volume, a locked file),
                // not a verdict about the container: the tags stay queued.
                throw new IOException("The tag library refused to save the tags.");
            }
            stream.Flush(true);
        }
        catch (TagsNotWritableException)
        {
            throw;
        }
        catch (Exception exception) when (exception is not (OutOfMemoryException or IOException or UnauthorizedAccessException or OperationCanceledException))
        {
            logger.LogInformation("Tags were not written into a {Extension} file ({ErrorType}).", Path.GetExtension(name ?? path), exception.GetType().Name);
            throw new TagsNotWritableException("The container cannot be written.", exception);
        }
    }

    /// <summary>
    /// Writes text fields of an MP3 again, so that they are stored in a Unicode encoding of ID3v2 («Исправить теги» of «Теги в старой
    /// кодировке»). An ID3v1 tag, which cannot hold Cyrillic, is removed once ID3v2 carries the fields.
    /// </summary>
    /// <param name="path">
    /// The file; the caller works on a copy.
    /// </param>
    /// <param name="fields">
    /// The text keyed by ID3v2.3 frame ID: <c>TIT2</c>, <c>TPE1</c>, <c>TALB</c>, <c>TPE2</c>, <c>TCON</c>.
    /// </param>
    /// <exception cref="TagsNotWritableException">
    /// The file is not an MP3 or its tags cannot be written.
    /// </exception>
    public void WriteText(string path, IReadOnlyDictionary<string, string> fields)
    {
        try
        {
            using var stream = files.OpenWrite(path, truncate: false);
            var sniff = ContainerSniffer.Sniff(stream);
            if (sniff.Container != ContainerKind.Mp3)
                throw new TagsNotWritableException("Only MP3 tags are written again in Unicode.");
            stream.Position = 0;
            var track = new Track(stream, sniff.MimeType);
            foreach (var (frame, value) in fields)
            {
                switch (frame)
                {
                    case "TIT2": track.Title = value; break;
                    case "TPE1": track.Artist = value; break;
                    case "TALB": track.Album = value; break;
                    case "TPE2": track.AlbumArtist = value; break;
                    case "TCON": track.Genre = value; break;
                }
            }

            if (!track.Save(ATL.AudioData.MetaDataIOFactory.TagType.ID3V2))
            {
                throw new IOException("The tag library refused to save the tags.");
            }

            stream.Position = 0;
            if (!new Track(stream, sniff.MimeType).Remove(ATL.AudioData.MetaDataIOFactory.TagType.ID3V1))
            {
                throw new IOException("The tag library refused to remove the ID3v1 tag.");
            }

            stream.Flush(true);
        }
        catch (TagsNotWritableException)
        {
            throw;
        }
        catch (Exception exception) when (exception is not (OutOfMemoryException or IOException or UnauthorizedAccessException or OperationCanceledException))
        {
            logger.LogInformation("Tags were not written again in Unicode ({ErrorType}).", exception.GetType().Name);
            throw new TagsNotWritableException("The tags cannot be written.", exception);
        }
    }

    /// <summary>
    /// The type of a saved picture from its name <c>&lt;sha&gt;.&lt;type&gt;.pic</c>.
    /// </summary>
    /// <param name="path">
    /// The saved picture.
    /// </param>
    /// <returns>
    /// The type, <see cref="PictureInfo.PIC_TYPE.Front"/> when the name does not say.
    /// </returns>
    internal static PictureInfo.PIC_TYPE PictureTypeOf(string path)
    {
        var parts = Path.GetFileName(path).Split('.');
        return parts.Length >= 3 && Enum.TryParse<PictureInfo.PIC_TYPE>(parts[^2], out var type) ? type : PictureInfo.PIC_TYPE.Front;
    }

    private static readonly string[] CompilationKeys = ["TCMP", "cpil", "COMPILATION", "ITUNESCOMPILATION"];

    private static void Set(Track track, string? key, string? value)
    {
        if (key is not null && !string.IsNullOrWhiteSpace(value))
        {
            track.AdditionalFields[key] = value;
        }
    }

    // The identifiers stand in the order of the names; a list with a gap would give them to the wrong artists.
    private static void SetArtists(Track track, string idKey, string namesKey, string? mbid, IReadOnlyList<CreditedArtist>? credits, bool replaces, bool forget)
    {
        if (idKey.LastIndexOf(':') is >= 0 and var colon)
        {
            namesKey = idKey[..(colon + 1)] + namesKey;
        }

        if (credits is { Count: > 0 } || replaces)
        {
            Remove(track, namesKey);
        }

        if (credits is { Count: > 0 } || forget)
        {
            Remove(track, idKey);
        }

        if (credits is { Count: > 0 })
        {
            Set(track, namesKey, string.Join(global::ATL.Settings.DisplayValueSeparator, credits.Select(c => c.Name)));
            mbid = credits.All(c => c.Mbid is not null) ? string.Join(global::ATL.Settings.DisplayValueSeparator, credits.Select(c => c.Mbid)) : null;
        }

        Set(track, idKey, mbid);
    }

    // Programs write one field under different prefixes.
    private static void Remove(Track track, string key)
    {
        foreach (var known in track.AdditionalFields.Keys.Where(known => TagReader.NormalizeKey(known) == TagReader.NormalizeKey(key)).ToList())
        {
            track.AdditionalFields.Remove(known);
        }
    }

    private sealed record Keys(string Recording, string Release, string ReleaseGroup, string Artist, string AlbumArtist, string ReleaseType, string Compilation)
    {
        private static readonly Keys Id3 = new("MusicBrainz Track Id", "MusicBrainz Album Id", "MusicBrainz Release Group Id", "MusicBrainz Artist Id",
            "MusicBrainz Album Artist Id", "MusicBrainz Album Type", "TCMP");

        private static readonly Keys Vorbis = new("MUSICBRAINZ_TRACKID", "MUSICBRAINZ_ALBUMID", "MUSICBRAINZ_RELEASEGROUPID", "MUSICBRAINZ_ARTISTID",
            "MUSICBRAINZ_ALBUMARTISTID", "MUSICBRAINZ_ALBUMTYPE", "COMPILATION");

        private static readonly Keys Mp4 = new("----:com.apple.iTunes:MusicBrainz Track Id", "----:com.apple.iTunes:MusicBrainz Album Id",
            "----:com.apple.iTunes:MusicBrainz Release Group Id", "----:com.apple.iTunes:MusicBrainz Artist Id",
            "----:com.apple.iTunes:MusicBrainz Album Artist Id", "----:com.apple.iTunes:MusicBrainz Album Type", "cpil");

        // By what the file is, not by its name: other programs look for the fields of a FLAC that somebody called .mp3 under the names of FLAC.
        public static Keys For(ContainerKind? container) => container switch
        {
            ContainerKind.Flac or ContainerKind.Ogg => Vorbis,
            ContainerKind.Mp4 => Mp4,
            _ => Id3,
        };
    }
}
