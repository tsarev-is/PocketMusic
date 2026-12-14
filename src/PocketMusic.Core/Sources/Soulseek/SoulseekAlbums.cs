using PocketMusic.Core.Acquisition.Discography;
using PocketMusic.Core.Search.Matching;
using PocketMusic.Core.Search.Text;

namespace PocketMusic.Core.Sources.Soulseek;

internal static class SoulseekAlbums
{
    // An estimate of an MP3 320 in kbps when the length of the track differs a little from the one of the album.
    private const int Mp3Full = 305;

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
        var lowest = int.MaxValue;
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
            lowest = Math.Min(lowest, measured.Bitrate ?? 0);

            var hit = new SoulseekHit(peer, file);
            matches.Add(target.Position, new(target.Position, SoulseekReference.Id(hit), parsed.Title, measured.DurationMs, file.Size,
                SoulseekReference.Address(hit)));
            unmatched.Remove(target);
        }

        // The tracks of the library are replaced one by one: a folder with a part of them is of use too, one with a stray track is not.
        if (owned ? matches.Count * 4 < edition.Tracks.Count || matches.Count < Math.Min(2, edition.Tracks.Count) : matches.Count * 10 < edition.Tracks.Count * 9)
            return null;

        // A folder shown by its peer often tells no bitrate, or tells it for some of the files: the size over the length of the tracks does.
        // The frames of an MP3 320 are never smaller, and a variable bitrate does not come near it in every track.
        int? bitrate = bitrates.Count == 1 ? bitrates.Single() : format == "mp3" && lowest is >= Mp3Full and < int.MaxValue ? 320 : null;
        var copy = new AlbumCopy(SoulseekReference.Id(new(peer, new(SoulseekPaths.ReleaseFolder(tracks[0].File.Path), 0))), edition.Title, edition.Artist,
            matches.Values.ToArray(), Officiality.TaggedFile, new(format, bitrate), SourceIds.Soulseek,
            Availability: peer.Availability,
            IsPlaylist: false) { Peer = peer };
        return new(copy, matches, edition.Tracks.Count, durationsMatched);
    }

    internal static bool TitleMatches(SoulseekTrack parsed, DiscographyTrack target) =>
        TranslitKey.Compute(parsed.Title) == TranslitKey.Compute(target.Title) &&
        RecordingMatcher.VersionOf(parsed.Title) == RecordingMatcher.VersionOf(target.Title);
}
