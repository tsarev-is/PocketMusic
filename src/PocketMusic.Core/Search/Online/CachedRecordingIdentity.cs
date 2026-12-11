using PocketMusic.Core.Metadata.MusicBrainz;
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
    /// Looks the recording up in the remembered answer for its title, artist and album.
    /// </summary>
    public async Task<string?> MbidOfAsync(NormalizedCopy copy, CancellationToken token)
    {
        if (copy.Artists.Count == 0)
            return null;
        var remembered = await musicBrainz.TryGetRememberedRecordingsAsync(new RecordingQuery(copy.Title, copy.Artists[0], copy.Raw.Album), token).ConfigureAwait(false);
        if (remembered is not { Count: > 0 })
            return null;
        var decision = RecordingMatcher.Decide(
            new MatchQuery(copy.Title, copy.Artists, copy.Raw.DurationMs),
            remembered.Select(r => new MatchCandidate<MbRecording>(r, r.Title, [r.ArtistText], r.LengthMs, r.Disambiguation)));
        return decision.Kind == MatchKind.Accepted ? decision.Ranked[0].Item.Id : null;
    }

    /// <summary>
    /// Gives the duration of the recording from the remembered answer, matched by the names only: the duration is what is compared.
    /// </summary>
    public async Task<long?> CanonicalLengthAsync(NormalizedCopy copy, CancellationToken token)
    {
        if (copy.Artists.Count == 0)
            return null;
        var remembered = await musicBrainz.TryGetRememberedRecordingsAsync(new RecordingQuery(copy.Title, copy.Artists[0], copy.Raw.Album), token).ConfigureAwait(false);
        if (remembered is not { Count: > 0 })
            return null;
        var decision = RecordingMatcher.Decide(
            new MatchQuery(copy.Title, copy.Artists, null),
            remembered.Select(r => new MatchCandidate<MbRecording>(r, r.Title, [r.ArtistText], null, r.Disambiguation)));
        return decision.Kind == MatchKind.Accepted ? decision.Ranked[0].Item.LengthMs : null;
    }

    /// <summary>
    /// Gives the artists of the remembered search for the name that carry exactly this name.
    /// </summary>
    public async Task<IReadOnlyList<ArtistIdentityChoice>> ArtistChoicesAsync(string name, CancellationToken token)
    {
        var remembered = await musicBrainz.TryGetRememberedArtistsAsync(name, token).ConfigureAwait(false);
        var exact = remembered?.Where(a => PocketMusic.Core.Text.NameNormalizer.Normalize(a.Name) == PocketMusic.Core.Text.NameNormalizer.Normalize(name)).ToList() ?? [];
        return exact.Count > 1 ? exact.Select(a => new ArtistIdentityChoice(a.Id, ArtistDetail(a))).ToList() : [];
    }

    /// <summary>
    /// Gets the disambiguation of an artist: the type, the country, the years and the note of MusicBrainz.
    /// </summary>
    /// <param name="artist">
    /// The artist.
    /// </param>
    /// <returns>
    /// «группа, GB, 1985», or the note alone.
    /// </returns>
    public static string ArtistDetail(MbArtist artist)
    {
        var type = artist.Type switch
        {
            "Group" => "группа",
            "Person" => "исполнитель",
            "Orchestra" => "оркестр",
            "Choir" => "хор",
            _ => "",
        };
        var begin = artist.Begin is { Length: >= 4 } b ? b[..4] : "";
        var end = artist.End is { Length: >= 4 } e ? e[..4] : "";
        var years = begin.Length > 0 ? end.Length > 0 ? begin + "–" + end : begin : "";
        return string.Join(", ", new[] { type, artist.Country ?? "", years, artist.Disambiguation ?? "" }.Where(p => p.Length > 0));
    }
}
