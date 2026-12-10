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
}
