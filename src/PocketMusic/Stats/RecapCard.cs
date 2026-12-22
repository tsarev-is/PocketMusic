using PocketMusic.Core.Recommendations.Recaps;

namespace PocketMusic.Stats;

/// <summary>
/// What a touch on a row of a card does.
/// </summary>
internal enum RecapRowKind
{
    /// <summary>
    /// Nothing: a genre or a month.
    /// </summary>
    Plain,

    /// <summary>
    /// Opens the artist.
    /// </summary>
    Artist,

    /// <summary>
    /// Opens the album.
    /// </summary>
    Album,

    /// <summary>
    /// Plays the playlist of the recap from this track.
    /// </summary>
    Track,
}

/// <summary>
/// A row of a card.
/// </summary>
/// <param name="Kind">
/// What it stands for.
/// </param>
/// <param name="Rank">
/// Its place, or <see langword="null"/> when the order is no rank.
/// </param>
/// <param name="Title">
/// The name.
/// </param>
/// <param name="Detail">
/// The numbers, or <see langword="null"/>.
/// </param>
/// <param name="Id">
/// The artist, the album or the track.
/// </param>
/// <param name="Share">
/// The length of a bar from 0 to 1, or <see langword="null"/> for a row without one.
/// </param>
internal sealed record RecapRow(RecapRowKind Kind, int? Rank, string Title, string? Detail, long Id = 0, double? Share = null)
{
    /// <summary>
    /// Whether a touch does something. What was heard only by streams has no page in the library and plays only in the radio and the mixes.
    /// </summary>
    internal bool Opens => Kind != RecapRowKind.Plain && Id > 0;

    internal string Speech => (Rank is { } rank ? rank + ". " : string.Empty) + Title + (Detail is null ? string.Empty : ", " + Detail);
}

/// <summary>
/// A card of a recap as text, the same for the screen and for the picture.
/// </summary>
/// <param name="Title">
/// What it tells about.
/// </param>
/// <param name="Number">
/// The big number, or <see langword="null"/> for a card with rows only.
/// </param>
/// <param name="Caption">
/// The caption of the number.
/// </param>
/// <param name="Note">
/// A line under them.
/// </param>
/// <param name="Rows">
/// The rows; the screen shows the first <see cref="RecapBuilder.TopSize"/> of a long list until the owner asks for all.
/// </param>
internal sealed record RecapCard(string Title, string? Number, string? Caption, string? Note, IReadOnlyList<RecapRow> Rows)
{
    /// <summary>
    /// How many rows stand on the card at first.
    /// </summary>
    internal int Shown { get; init; } = int.MaxValue;

    /// <summary>
    /// Whether two cards look the same: the rows are compared one by one.
    /// </summary>
    internal bool SameAs(RecapCard other) => this with { Rows = other.Rows } == other && Rows.SequenceEqual(other.Rows);

    /// <summary>
    /// The number with its caption, or the title and the first row: what TalkBack says when the card comes.
    /// </summary>
    internal string Speech => string.Join(". ", new[]
    {
        Title, Number is null ? null : (Number + " " + Caption).Trim(), Note, Number is null && Rows.Count > 0 ? Rows[0].Speech : null,
    }.Where(part => !string.IsNullOrEmpty(part)));
}
