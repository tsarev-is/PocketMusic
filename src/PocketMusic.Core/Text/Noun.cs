namespace PocketMusic.Core.Text;

/// <summary>
/// The counted words every formatter knows.
/// </summary>
public enum Noun
{
    /// <summary>
    /// Track.
    /// </summary>
    Track,

    /// <summary>
    /// Album.
    /// </summary>
    Album,

    /// <summary>
    /// Artist.
    /// </summary>
    Artist,

    /// <summary>
    /// Playlist.
    /// </summary>
    Playlist,

    /// <summary>
    /// File.
    /// </summary>
    File,

    /// <summary>
    /// Copy of a file.
    /// </summary>
    Copy,

    /// <summary>
    /// Day.
    /// </summary>
    Day,

    /// <summary>
    /// Hour.
    /// </summary>
    Hour,

    /// <summary>
    /// Minute.
    /// </summary>
    Minute,

    /// <summary>
    /// Second.
    /// </summary>
    Second,
}

/// <summary>
/// The common counted words in the interface language.
/// </summary>
public static class Nouns
{
    /// <summary>
    /// Track counts.
    /// </summary>
    public static PluralForms Track => TextFormat.Current.Noun(Noun.Track);

    /// <summary>
    /// Album counts.
    /// </summary>
    public static PluralForms Album => TextFormat.Current.Noun(Noun.Album);

    /// <summary>
    /// Artist counts.
    /// </summary>
    public static PluralForms Artist => TextFormat.Current.Noun(Noun.Artist);

    /// <summary>
    /// Playlist counts.
    /// </summary>
    public static PluralForms Playlist => TextFormat.Current.Noun(Noun.Playlist);

    /// <summary>
    /// File counts.
    /// </summary>
    public static PluralForms File => TextFormat.Current.Noun(Noun.File);

    /// <summary>
    /// Counts of file copies.
    /// </summary>
    public static PluralForms Copy => TextFormat.Current.Noun(Noun.Copy);

    /// <summary>
    /// Day counts.
    /// </summary>
    public static PluralForms Day => TextFormat.Current.Noun(Noun.Day);

    /// <summary>
    /// Hour counts.
    /// </summary>
    public static PluralForms Hour => TextFormat.Current.Noun(Noun.Hour);

    /// <summary>
    /// Minute counts.
    /// </summary>
    public static PluralForms Minute => TextFormat.Current.Noun(Noun.Minute);

    /// <summary>
    /// Second counts.
    /// </summary>
    public static PluralForms Second => TextFormat.Current.Noun(Noun.Second);
}
