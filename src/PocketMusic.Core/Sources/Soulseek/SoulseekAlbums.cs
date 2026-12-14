using PocketMusic.Core.Acquisition.Discography;
using PocketMusic.Core.Search.Matching;
using PocketMusic.Core.Search.Text;

namespace PocketMusic.Core.Sources.Soulseek;

internal static class SoulseekAlbums
{
    internal static AlbumCandidate? Match(DiscographyEdition edition, SoulseekPeer peer, IReadOnlyList<SoulseekFile> files, bool owned = false)
    {
        var tracks = files.Where(file => SoulseekPaths.IsAudio(file.Path)).Select(file => (File: file, Parsed: SoulseekPaths.Parse(file))).ToList();
        if (edition.Tracks.Count == 0 || tracks.Count == 0 || !owned && tracks.Count > edition.Tracks.Count ||
            tracks.Count == 1 && files.Any(file => file.Path.EndsWith(".cue", StringComparison.OrdinalIgnoreCase)))
            return null;

        var format = tracks[0].Parsed.Extension;
        var version = RecordingMatcher.VersionOf(edition.Title);
        if (edition.Types.HasFlag(ReleaseTypes.Live)) version |= RecordingVersion.Live;
        if (edition.Types.HasFlag(ReleaseTypes.Remix)) version |= RecordingVersion.Remix;
        if (tracks.Any(t => t.Parsed.Extension != format ||
                (RecordingMatcher.VersionOf(t.Parsed.Album) & ~RecordingVersion.Remaster & ~version) != RecordingVersion.Original))
            return null;

        var unmatched = edition.Tracks.ToList();
        var matches = new Dictionary<int, AlbumCopyTrack>();
        var durationsMatched = 0;
        var bitrates = new HashSet<int>();
        foreach (var (file, parsed) in tracks)
        {
            var options = unmatched.Where(t => TitleMatches(parsed, t)).ToList();
            var target = options.FirstOrDefault(t => t.Number == parsed.Number && (parsed.Disc is null || t.Disc == parsed.Disc));
            target ??= options.Count == 1 ? options[0] : null;
            if (target is null || parsed.DurationMs is { } actual && target.DurationMs is { } expected &&
                !DiscographyMatching.DurationMatches(actual, expected))
            {
                // The library may have the album without some of its tracks.
                if (owned)
                    continue;
                return null;
            }

            durationsMatched += parsed.DurationMs is null ? 0 : 1;
            var measured = SoulseekPaths.Parse(file, target.DurationMs);
            if (file.Bitrate is { } rate)
                bitrates.Add(rate);
            else if (format == "mp3" && measured.Labels.Contains("320"))
                bitrates.Add(320);

            var hit = new SoulseekHit(peer, file);
            matches.Add(target.Position, new(target.Position, SoulseekReference.Id(hit), parsed.Title, measured.DurationMs, file.Size,
                SoulseekReference.Address(hit)));
            unmatched.Remove(target);
        }

        if (matches.Count * 10 < edition.Tracks.Count * 9)
            return null;

        var copy = new AlbumCopy(SoulseekReference.Id(new(peer, new(SoulseekPaths.ReleaseFolder(tracks[0].File.Path), 0))), edition.Title, edition.Artist,
            matches.Values.ToArray(), Officiality.TaggedFile, new(format, bitrates.Count == 1 ? bitrates.Single() : null), SourceIds.Soulseek,
            Availability: peer.Availability,
            IsPlaylist: false) { Peer = peer };
        return new(copy, matches, edition.Tracks.Count, durationsMatched);
    }

    internal static bool TitleMatches(SoulseekTrack parsed, DiscographyTrack target) =>
        TranslitKey.Compute(parsed.Title) == TranslitKey.Compute(target.Title) &&
        RecordingMatcher.VersionOf(parsed.Title) == RecordingMatcher.VersionOf(target.Title);
}
