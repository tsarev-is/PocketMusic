using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Search.Online;
using PocketMusic.Core.Sources;
using PocketMusic.Tests.Acquisition;
using PocketMusic.Tests.Library;

namespace PocketMusic.Tests.Search;

/// <summary>
/// A source of the network search that answers from a list and remembers every request.
/// </summary>
internal sealed class FakeSource : ISearchSource
{
    public string Id { get; init; } = "YouTubeMusic";

    public string DisplayName { get; init; } = "YouTube Music";

    public OutboundProvider Provider { get; init; } = OutboundProvider.YouTubeMusic;

    public bool IsEnabled { get; set; } = true;

    public bool CanPreview { get; init; } = true;

    public SourceQueryStyle QueryStyle { get => Broken is { } broken ? throw broken : field; init; } = SourceQueryStyle.Text;

    /// <summary>
    /// Breaks the search itself before any source is asked.
    /// </summary>
    public Exception? Broken { get; set; }

    public bool PlansOwnVariants { get; init; }

    public TimeSpan? SearchTimeout { get; init; }

    /// <summary>
    /// What the source does before its first query (a key of its web API), or <see langword="null"/>.
    /// </summary>
    public Func<CancellationToken, Task>? Prepare { get; init; }

    public Task PrepareAsync(OutboundIntent intent, CancellationToken token) => Prepare?.Invoke(token) ?? Task.CompletedTask;

    public List<(string Query, OutboundOperation Operation)> Calls { get; } = [];

    public Func<string, IReadOnlyList<RawResult>> Results { get; set; } = _ => [];

    public SourceFailure? Failure { get; set; }

    /// <summary>
    /// The refusal of the server behind <see cref="Failure"/>, when the test tells it.
    /// </summary>
    public Exception? Refusal { get; set; }

    /// <summary>
    /// Runs before an answer, with the permission of the request.
    /// </summary>
    public Func<OutboundIntent, CancellationToken, Task>? BeforeAnswer { get; set; }

    /// <summary>
    /// Results given before the source fails (a partial answer).
    /// </summary>
    public IReadOnlyList<RawResult> Partial { get; set; } = [];

    /// <summary>
    /// Keeps the source busy after its results until the test lets it end.
    /// </summary>
    public Task? AfterResults { get; set; }

    /// <summary>
    /// Holds the answer until the test lets it go.
    /// </summary>
    public TaskCompletionSource? Gate { get; set; }

    public async IAsyncEnumerable<RawResult> SearchAsync(string query, OutboundIntent intent, [EnumeratorCancellation] CancellationToken token)
    {
        Calls.Add((query, intent.Operation));
        if (Gate is { } gate)
            await gate.Task.WaitAsync(token);
        if (BeforeAnswer is { } before)
            await before(intent, token);
        foreach (var result in Partial)
            yield return result;
        if (Failure is { } failure)
            throw new SourceSearchException(failure, Refusal);
        foreach (var result in Results(query))
            yield return result;
        if (AfterResults is { } after)
            await after.WaitAsync(token);
    }
}

/// <summary>
/// The pictures of the results from the memory of the test: a 1 by 1 image for every address, and the list of what was asked.
/// </summary>
internal sealed class FakeArtwork : IArtworkSource
{
    /// <summary>
    /// A small image that the platform of the tests can decode (made when first needed, inside a headless test).
    /// </summary>
    public static byte[] Png
    {
        get
        {
            using var bitmap = new Avalonia.Media.Imaging.WriteableBitmap(new Avalonia.PixelSize(4, 4), new Avalonia.Vector(96, 96), Avalonia.Platform.PixelFormat.Bgra8888,
                Avalonia.Platform.AlphaFormat.Opaque);
            using var stream = new MemoryStream();
            bitmap.Save(stream, Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
            return stream.ToArray();
        }
    }

    public List<(OutboundIntent? Intent, string Url, int SizePx)> Calls { get; } = [];

    public Task<byte[]?> LoadAsync(OutboundIntent? intent, string url, int sizePx, CancellationToken token)
    {
        Calls.Add((intent, url, sizePx));
        return Task.FromResult<byte[]?>(intent is null ? null : Png);
    }
}

/// <summary>
/// Results as the parser makes them.
/// </summary>
internal static class Raws
{
    public static RawResult Track(string id, string title, string artist, string? album = "Album", long? durationMs = 200_000, double officiality = 1.0, long? popularity = null) =>
        new(RawKind.Track, "YouTubeMusic", id, title, [artist], album, durationMs, officiality)
        {
            ArtistId = "UC" + artist.Replace(' ', '_'),
            Popularity = popularity,
            ThumbnailUrl = "https://yt3.googleusercontent.com/" + id + "=w60-h60-l90-rj",
        };

    public static RawResult Album(string id, string title, string artist, int? year = 1997) =>
        new(RawKind.Album, "YouTubeMusic", id, title, [artist], null, null, 1.0) { Year = year, ReleaseType = "Album", ArtistId = "UC" + artist.Replace(' ', '_'), ThumbnailUrl = "https://yt3.googleusercontent.com/" + id + "=w60-h60-l90-rj" };

    public static RawResult Artist(string id, string name) => new(RawKind.Artist, "YouTubeMusic", id, name, [name], null, null, 1.0)
        { ArtistId = id, ThumbnailUrl = "https://yt3.googleusercontent.com/" + id + "=w120-h120-l90-rj" };
}

internal static class OnlineRig
{
    public static OnlineSearch Create(TempLibrary library, FakeSource source, FakeNetwork? network = null, OnlineSearchTuning? tuning = null,
        IArtworkSource? artwork = null) =>
        Create(library, [source], network, tuning, artwork);

    public static OnlineSearch Create(TempLibrary library, IEnumerable<ISearchSource> sources, FakeNetwork? network = null, OnlineSearchTuning? tuning = null,
        IArtworkSource? artwork = null, IArtistAliases? aliases = null,
        PocketMusic.Core.Recommendations.Evaluation.IPopularityObserver? popularity = null) =>
        new(sources, new CollectionMatcher(library.Database, new AlbumTotals()), network, library.Time, NullLogger<OnlineSearch>.Instance, null,
            tuning ?? new OnlineSearchTuning(TimeSpan.FromSeconds(5)), artwork, aliases, popularity);

    /// <summary>
    /// Runs one search to its end and returns the last snapshot.
    /// </summary>
    public static async Task<OnlineResults> RunAsync(OnlineSearch search, string query, SearchTrigger trigger = SearchTrigger.Find)
    {
        var intent = OutboundIntent.Search(true, trigger, query, TimeSpan.FromMilliseconds(500))!;
        OnlineResults? last = null;
        await foreach (var snapshot in search.SearchAsync(query, intent, CancellationToken.None))
            last = snapshot;
        return last!;
    }
}
