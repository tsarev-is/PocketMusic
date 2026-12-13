using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Playback;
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
        if (!PreviewController.CanPreview(candidate.Source))
            return;
        var prefix = candidate.Source + ":";
        var id = candidate.Ref.StartsWith(prefix, StringComparison.Ordinal) ? candidate.Ref[prefix.Length..] : candidate.Ref;
        var raw = new RawResult(RawKind.Track, candidate.Source, id, candidate.Title, [], null, candidate.DurationMs, 0.5)
        {
            ArtistId = candidate.PageId, AlbumId = candidate.ReleaseId,
        };
        _ = preview.StartAsync(ResultNormalizer.Normalize(raw));
    }
}

/// <summary>
/// «Послушать новую» of «Нужна проверка»: plays the downloaded copy that waits in staging, as a preview that gives the queue back.
/// </summary>
public interface IStagedCopyPreview
{
    /// <summary>
    /// Plays the copy.
    /// </summary>
    /// <param name="path">
    /// The staged file.
    /// </param>
    /// <param name="title">
    /// The title shown while it plays.
    /// </param>
    void Play(string path, string title);
}

/// <summary>
/// Plays a staged copy through the preview of the main player.
/// </summary>
/// <param name="playback">
/// The preview of the player.
/// </param>
public sealed class StagedCopyPreview(IPreviewPlayback playback) : IStagedCopyPreview
{
    /// <inheritdoc />
    public void Play(string path, string title) =>
        _ = playback.StartPreview(new PreviewItem("staged:" + path, new Uri(path).AbsoluteUri, new Dictionary<string, string>(), title, null, null));
}
