namespace PocketMusic.Tests.Library;

/// <summary>
/// Audio fixtures and tagged copies of them for the tests.
/// </summary>
internal static class AudioFiles
{
    /// <summary>
    /// Folder of the committed fixtures in the test output.
    /// </summary>
    public static string Directory => Path.Combine(TestContext.CurrentContext.TestDirectory, "Fixtures", "audio");

    /// <summary>
    /// Absolute path of a fixture.
    /// </summary>
    public static string Fixture(string name)
    {
        return Path.Combine(Directory, name);
    }

    /// <summary>
    /// Copies a fixture to <paramref name="target"/>, creating its folder.
    /// </summary>
    public static string Copy(string fixture, string target)
    {
        System.IO.Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        File.Copy(Fixture(fixture), target, overwrite: true);
        return target;
    }

    /// <summary>
    /// Writes a tagged copy of an untagged fixture (<c>plain.mp3</c> by default) with ATL.
    /// </summary>
    public static string Tagged(
        string target,
        string? title = null,
        string? artist = null,
        string? album = null,
        string? albumArtist = null,
        int? trackNo = null,
        int? discNo = null,
        int? year = null,
        bool compilation = false,
        string basis = "plain.mp3",
        byte[]? picture = null,
        string? comment = null)
    {
        Copy(basis, target);
        var track = new ATL.Track(target);
        if (title is not null)
        {
            track.Title = title;
        }

        if (artist is not null)
        {
            track.Artist = artist;
        }

        if (album is not null)
        {
            track.Album = album;
        }

        if (albumArtist is not null)
        {
            track.AlbumArtist = albumArtist;
        }

        if (trackNo is not null)
        {
            track.TrackNumber = trackNo;
        }

        if (discNo is not null)
        {
            track.DiscNumber = discNo;
        }

        if (year is not null)
        {
            track.Year = year;
        }

        if (comment is not null)
        {
            track.Comment = comment;
        }

        if (compilation)
        {
            track.AdditionalFields[basis.EndsWith(".mp3", StringComparison.Ordinal) ? "TCMP" : "COMPILATION"] = "1";
        }

        if (picture is not null)
        {
            track.EmbeddedPictures.Add(ATL.PictureInfo.fromBinaryData(picture, ATL.PictureInfo.PIC_TYPE.Front));
        }

        if (!track.Save())
        {
            throw new InvalidOperationException("ATL could not write tags to " + target);
        }

        return target;
    }
}
