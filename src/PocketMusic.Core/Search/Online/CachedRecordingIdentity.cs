using PocketMusic.Core.Metadata.MusicBrainz;
using PocketMusic.Core.Resources;
using PocketMusic.Core.Search.Matching;

namespace PocketMusic.Core.Search.Online;

/// <summary>
/// Gives the MBID of a network recording from the MusicBrainz answers the app already remembers. It never asks the network: a search
/// result without a remembered answer has no MBID, and the clustering uses the names and the duration.
/// </summary>
/// <param name="musicBrainz">
/// The MusicBrainz client, used only for its remembered answers.
/// </param>
public sealed class CachedRecordingIdentity(MusicBrainzClient musicBrainz) : IRecordingIdentity
{
    /// <summary>
    /// Each search keeps its own answers, including misses. A later search sees newly cached metadata.
    /// </summary>
    public Func<NormalizedCopy, CancellationToken, Task<(string? Mbid, long? Length)>> CreateLookup()
    {
        var answers = new Dictionary<string, IReadOnlyList<MbRecording>?>(StringComparer.Ordinal);
        return (copy, token) => IdentifyAsync(copy, answers, token);
    }

    public async Task<string?> MbidOfAsync(NormalizedCopy copy, CancellationToken token) =>
        (await IdentifyAsync(copy, null, token).ConfigureAwait(false)).Mbid;

    public async Task<long?> CanonicalLengthAsync(NormalizedCopy copy, CancellationToken token) =>
        (await IdentifyAsync(copy, null, token).ConfigureAwait(false)).Length;

    private async Task<(string? Mbid, long? Length)> IdentifyAsync(NormalizedCopy copy,
        Dictionary<string, IReadOnlyList<MbRecording>?>? answers, CancellationToken token)
    {
        if (copy.Artists.Count == 0)
            return default;
        var query = new RecordingQuery(copy.Title, copy.Artists[0], copy.Raw.Album);
        var key = MusicBrainzClient.SearchKey(query);
        if (answers is null || !answers.TryGetValue(key, out var remembered))
        {
            remembered = await musicBrainz.TryGetRememberedRecordingsAsync(query, token).ConfigureAwait(false);
            answers?.Add(key, remembered);
        }
        if (remembered is not { Count: > 0 })
            return default;

        // The duration may rule out the ID, but must not prevent a warning about the length of the copy.
        MbRecording? Match(long? duration)
        {
            var decision = RecordingMatcher.Decide(new MatchQuery(copy.Title, copy.Artists, duration) { Version = copy.Version },
                remembered.Select(r => new MatchCandidate<MbRecording>(r, r.Title, [r.ArtistText], r.LengthMs, r.Disambiguation)));
            return decision.Kind == MatchKind.Accepted ? decision.Ranked[0].Item : null;
        }
        var canonical = Match(null);
        var recording = copy.Raw.DurationMs is { } ms ? Match(ms) : canonical;
        return (recording?.Id, canonical?.LengthMs);
    }

    /// <summary>
    /// Gives the artists of the remembered search for the name that carry exactly this name.
    /// </summary>
    public async Task<IReadOnlyList<ArtistIdentityChoice>> ArtistChoicesAsync(string name, CancellationToken token)
    {
        var remembered = await musicBrainz.TryGetRememberedArtistsAsync(name, token).ConfigureAwait(false);
        var exact = remembered?.Where(a => PocketMusic.Core.Text.NameNormalizer.Normalize(a.Name) == PocketMusic.Core.Text.NameNormalizer.Normalize(name)).ToList() ?? [];
        return exact.Select(a => new ArtistIdentityChoice(a.Id, ArtistDetail(a), a.Type)).ToList();
    }

    /// <summary>
    /// Gets the name of a type of artist in the language of the interface.
    /// </summary>
    /// <param name="type">
    /// The type as MusicBrainz names it.
    /// </param>
    /// <returns>
    /// «группа», or nothing for a type without a word of its own.
    /// </returns>
    internal static string TypeName(string? type) => type switch
    {
        "Group" => CoreStrings.Search_ArtistGroup,
        "Person" => CoreStrings.Search_ArtistPerson,
        "Orchestra" => CoreStrings.Search_ArtistOrchestra,
        "Choir" => CoreStrings.Search_ArtistChoir,
        _ => "",
    };

    /// <summary>
    /// Gets the disambiguation of an artist without its type: the country, the years and the note of MusicBrainz.
    /// </summary>
    /// <param name="artist">
    /// The artist.
    /// </param>
    /// <returns>
    /// «GB, 1985», or the note alone.
    /// </returns>
    public static string ArtistDetail(MbArtist artist)
    {
        var begin = artist.Begin is { Length: >= 4 } b ? b[..4] : "";
        var end = artist.End is { Length: >= 4 } e ? e[..4] : "";
        var years = begin.Length > 0 ? end.Length > 0 ? begin + "–" + end : begin : "";
        return string.Join(", ", new[] { artist.Country ?? "", years, artist.Disambiguation ?? "" }.Where(p => p.Length > 0));
    }
}
