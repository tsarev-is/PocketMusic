namespace PocketMusic.Core.Text;

/// <summary>
/// Selects the Russian singular, few or many form for an integer count.
/// </summary>
public readonly record struct RuPlural(string One, string Few, string Many)
{
    /// <summary>
    /// Russian noun forms for track counts.
    /// </summary>
    public static readonly RuPlural Track = new("трек", "трека", "треков");

    /// <summary>
    /// Russian noun forms for album counts.
    /// </summary>
    public static readonly RuPlural Album = new("альбом", "альбома", "альбомов");

    /// <summary>
    /// Russian noun forms for artist counts.
    /// </summary>
    public static readonly RuPlural Artist = new("исполнитель", "исполнителя", "исполнителей");

    /// <summary>
    /// Russian noun forms for playlist counts.
    /// </summary>
    public static readonly RuPlural Playlist = new("плейлист", "плейлиста", "плейлистов");

    /// <summary>
    /// Russian noun forms for file counts.
    /// </summary>
    public static readonly RuPlural File = new("файл", "файла", "файлов");

    /// <summary>
    /// Russian noun forms for counts of previous file copies.
    /// </summary>
    public static readonly RuPlural Copy = new("копия", "копии", "копий");

    /// <summary>
    /// Russian noun forms for day counts.
    /// </summary>
    public static readonly RuPlural Day = new("день", "дня", "дней");

    /// <summary>
    /// Russian noun forms for minute counts.
    /// </summary>
    public static readonly RuPlural Minute = new("минута", "минуты", "минут");

    /// <summary>
    /// Russian noun forms for second counts.
    /// </summary>
    public static readonly RuPlural Second = new("секунда", "секунды", "секунд");

    /// <summary>
    /// Russian noun forms for hour counts.
    /// </summary>
    public static readonly RuPlural Hour = new("час", "часа", "часов");

    /// <summary>
    /// Selects the noun form for the given integer.
    /// </summary>
    public string Form(long count)
    {
        int ending = (int)Math.Abs(count % 100);
        if (ending is >= 11 and <= 14) return Many;
        return (ending % 10) switch { 1 => One, >= 2 and <= 4 => Few, _ => Many };
    }

    /// <summary>
    /// Formats the number and its matching noun together.
    /// </summary>
    public string Count(long count) => $"{RuNumber.Format(count)} {Form(count)}";
}
