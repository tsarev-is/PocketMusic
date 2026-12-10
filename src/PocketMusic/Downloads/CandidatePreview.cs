using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Preview;
using PocketMusic.Core.Search.Online;
using PocketMusic.Core.Sources;

namespace PocketMusic.Downloads;

/// <summary>
/// «Послушать фрагмент» of a copy offered on the sheet «Нужен ваш выбор»: the preview of the playback.
/// </summary>
/// <param name="preview">
/// The preview.
/// </param>
public sealed class CandidatePreview(PreviewController preview) : ICandidatePreview
{
    /// <inheritdoc />
    public void Play(DownloadCandidate candidate)
    {
        var prefix = candidate.Source + ":";
        var id = candidate.Ref.StartsWith(prefix, StringComparison.Ordinal) ? candidate.Ref[prefix.Length..] : candidate.Ref;
        var raw = new RawResult(RawKind.Track, candidate.Source, id, candidate.Title, [], null, candidate.DurationMs, 0.5);
        _ = preview.StartAsync(ResultNormalizer.Normalize(raw));
    }
}
