using System.Globalization;
using PocketMusic.Core.Metadata.Outbound;

namespace PocketMusic.Core.Sources.SoundCloud;

/// <summary>
/// The catalog of a SoundCloud account: its albums and playlists, and the first page of its tracks.
/// </summary>
/// <param name="Account">
/// The account.
/// </param>
/// <param name="Albums">
/// The releases (albums, EPs, singles).
/// </param>
/// <param name="Playlists">
/// The playlists that are not releases.
/// </param>
/// <param name="Tracks">
/// The first page of the tracks, the newest first.
/// </param>
public sealed record SoundCloudAccountCatalog(SoundCloudUser Account, IReadOnlyList<SoundCloudPlaylist> Albums, IReadOnlyList<SoundCloudPlaylist> Playlists,
    SoundCloudPage<SoundCloudTrack> Tracks);

/// <summary>
/// Reads the catalog of an account page by page, under the label of the artist catalog: only when the owner opens the account or
/// collects a discography.
/// </summary>
/// <param name="client">
/// The client of api-v2.
/// </param>
/// <param name="services">
/// The switches of the services.
/// </param>
public sealed class SoundCloudCatalog(SoundCloudClient client, ExternalServices services)
{
    /// <summary>
    /// Whether SoundCloud is switched on.
    /// </summary>
    public bool IsEnabled => services.IsEnabled(OutboundProvider.SoundCloud);

    /// <summary>
    /// Opens an account: the account, its releases and playlists, and the first page of its tracks.
    /// </summary>
    /// <param name="accountId">
    /// The ID of the account.
    /// </param>
    /// <param name="token">
    /// Cancels the requests.
    /// </param>
    /// <returns>
    /// The catalog.
    /// </returns>
    /// <param name="intent">
    /// The label of the owner's action, shared by every request of it (one row of the journal), or <see langword="null"/> for a new one.
    /// </param>
    /// <exception cref="SoundCloudException">
    /// <see cref="SoundCloudError.NotFound"/> for an account that is deleted or closed; another class when SoundCloud did not answer.
    /// </exception>
    public async Task<SoundCloudAccountCatalog> OpenAsync(string accountId, CancellationToken token, OutboundIntent? intent = null)
    {
        var id = Check(accountId);
        intent ??= OutboundIntent.ArtistDiscography;
        return await RecordAsync(async () =>
        {
            var deadline = client.Deadline(client.Tuning.LongTime);
            var account = SoundCloudParser.User(await client.GetAsync("users/" + id, intent, deadline, token).ConfigureAwait(false));
            var size = client.Tuning.PageSize;
            var albums = ReleasesAsync($"users/{id}/albums?limit={size}&offset=0&linked_partitioning=1", intent, deadline, token);
            var playlists = ReleasesAsync($"users/{id}/playlists_without_albums?limit={size}&offset=0&linked_partitioning=1", intent, deadline, token);
            var tracks = client.GetAsync($"users/{id}/tracks?limit={size}&offset=0&linked_partitioning=1", intent, deadline, token);
            await Task.WhenAll(albums, playlists, tracks).ConfigureAwait(false);
            return new SoundCloudAccountCatalog(account, await albums.ConfigureAwait(false), await playlists.ConfigureAwait(false),
                Tracks(await tracks.ConfigureAwait(false)));
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// Reads the newest tracks of an account with one request.
    /// </summary>
    /// <param name="accountId">
    /// The ID of the account.
    /// </param>
    /// <param name="intent">
    /// The label of the request.
    /// </param>
    /// <param name="token">
    /// Cancels the reading.
    /// </param>
    /// <returns>
    /// The first page of the tracks.
    /// </returns>
    internal Task<SoundCloudPage<SoundCloudTrack>> TracksAsync(string accountId, OutboundIntent intent, CancellationToken token)
    {
        var id = Check(accountId);
        return RecordAsync(async () => Tracks(await client.GetAsync($"users/{id}/tracks?limit={client.Tuning.PageSize}&offset=0&linked_partitioning=1",
            intent, client.Deadline(client.Tuning.LongTime), token).ConfigureAwait(false)));
    }

    /// <summary>
    /// Reads the next page of the tracks.
    /// </summary>
    /// <param name="page">
    /// The page before it.
    /// </param>
    /// <param name="token">
    /// Cancels the request.
    /// </param>
    /// <param name="intent">
    /// The label of the owner's action, shared by every request of it (one row of the journal), or <see langword="null"/> for a new one.
    /// </param>
    /// <returns>
    /// The next page; an empty page without a next address after the last one.
    /// </returns>
    public async Task<SoundCloudPage<SoundCloudTrack>> MoreTracksAsync(SoundCloudPage<SoundCloudTrack> page, CancellationToken token,
        OutboundIntent? intent = null)
    {
        // The address of the next page comes from the service: only the tracks of an account are followed.
        if (!page.HasMore || !Uri.TryCreate(page.NextHref, UriKind.Absolute, out var next) || next.AbsolutePath.Split('/') is not ["", "users", _, "tracks"])
            return new SoundCloudPage<SoundCloudTrack>([], null);
        if (!IsEnabled)
            throw new SoundCloudException(SoundCloudError.Disabled, "service_disabled");
        return await RecordAsync(async () => Tracks(await client.GetAsync(page.NextHref!, intent ?? OutboundIntent.ArtistDiscography,
            client.Deadline(client.Tuning.LongTime), token).ConfigureAwait(false))).ConfigureAwait(false);
    }

    /// <summary>
    /// Reads a release with every track whole: the tail of a long list, which the answer gives as IDs, is read by its IDs.
    /// </summary>
    /// <param name="releaseId">
    /// The ID of the album or playlist.
    /// </param>
    /// <param name="token">
    /// Cancels the requests.
    /// </param>
    /// <returns>
    /// The release.
    /// </returns>
    public async Task<SoundCloudPlaylist> ReleaseAsync(string releaseId, CancellationToken token)
    {
        if (!IsEnabled)
            throw new SoundCloudException(SoundCloudError.Disabled, "service_disabled");
        var id = long.TryParse(releaseId, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number > 0
            ? number.ToString(CultureInfo.InvariantCulture)
            : throw new SoundCloudException(SoundCloudError.NotFound, "bad_release_id");
        var intent = OutboundIntent.ArtistDiscography;
        return await RecordAsync(async () =>
        {
            var deadline = client.Deadline(client.Tuning.LongTime);
            var release = SoundCloudParser.Playlist(await client.GetAsync("playlists/" + id, intent, deadline, token).ConfigureAwait(false));
            return (await WholeAsync([release], intent, deadline, token).ConfigureAwait(false))[0];
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// Replaces the tracks releases give as IDs only by the tracks themselves: the IDs of all the releases are read together, 50 per
    /// request, and at most <see cref="MaxLookups"/> of them, so that an account of many releases costs a few requests.
    /// </summary>
    /// <param name="releases">
    /// The releases.
    /// </param>
    /// <param name="token">
    /// Cancels the requests.
    /// </param>
    /// <param name="intent">
    /// The label of the owner's action, shared by every request of it (one row of the journal), or <see langword="null"/> for a new one.
    /// </param>
    /// <returns>
    /// The releases in their order, with whole tracks; a track SoundCloud no longer gives, or one past the bound, stays an ID.
    /// </returns>
    public async Task<IReadOnlyList<SoundCloudPlaylist>> WholeAsync(IReadOnlyList<SoundCloudPlaylist> releases, CancellationToken token,
        OutboundIntent? intent = null) =>
        await RecordAsync(() => WholeAsync(releases, intent ?? OutboundIntent.ArtistDiscography, client.Deadline(client.Tuning.LongTime), token))
            .ConfigureAwait(false);

    /// <summary>
    /// The most tracks given only by their IDs that one reading of releases looks up.
    /// </summary>
    public const int MaxLookups = 200;

    /// <summary>
    /// Finds the account of an artist for its discography: a verified account with the name of the artist first, then an account with
    /// that name.
    /// </summary>
    /// <param name="artist">
    /// The name of the artist.
    /// </param>
    /// <param name="token">
    /// Cancels the request.
    /// </param>
    /// <param name="intent">
    /// The label of the owner's action, shared by every request of it (one row of the journal), or <see langword="null"/> for a new one.
    /// </param>
    /// <returns>
    /// The account, or <see langword="null"/> when no account has the name.
    /// </returns>
    public async Task<SoundCloudUser?> FindAccountAsync(string artist, CancellationToken token, OutboundIntent? intent = null)
    {
        if (!IsEnabled)
            throw new SoundCloudException(SoundCloudError.Disabled, "service_disabled");
        return await RecordAsync(async () =>
        {
            var json = await client.GetAsync("search/users?q=" + Uri.EscapeDataString(artist) + "&limit=" + client.Tuning.SearchLimit + "&offset=0&linked_partitioning=1",
                intent ?? OutboundIntent.ArtistDiscography, client.Deadline(client.Tuning.LongTime), token).ConfigureAwait(false);
            var named = SoundCloudParser.Page(json, SoundCloudParser.User).Items
                .Where(u => SoundCloudOfficiality.Of(u with { Verified = false }, [artist]) >= SoundCloudOfficiality.ArtistAccount).ToList();
            return named.FirstOrDefault(u => u.Verified) ?? named.FirstOrDefault();
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// Tells whether a track of a release can be had: whole, with a free stream.
    /// </summary>
    /// <param name="track">
    /// The track.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when it can be downloaded without an account.
    /// </returns>
    public static bool Available(SoundCloudTrack track) => !track.IsStub && track.Restriction == SourceRestriction.None && track.BestStream is not null;

    /// <summary>
    /// Tells which account uploaded a track.
    /// </summary>
    /// <param name="trackId">
    /// The ID of the track.
    /// </param>
    /// <param name="intent">
    /// The label of the request.
    /// </param>
    /// <param name="token">
    /// Cancels the request.
    /// </param>
    /// <returns>
    /// The ID of the account, or <see langword="null"/> for a track SoundCloud no longer has.
    /// </returns>
    internal Task<string?> UploaderAsync(string trackId, OutboundIntent intent, CancellationToken token)
    {
        var id = Check(trackId);
        return RecordAsync(async () => SoundCloudParser.Tracks(await client.GetAsync("tracks?ids=" + id, intent, client.Deadline(client.Tuning.LongTime), token)
            .ConfigureAwait(false)).FirstOrDefault()?.User?.Id.ToString(CultureInfo.InvariantCulture));
    }

    /// <summary>
    /// Finds the sets of an account that hold a track and others. The pages are read until one has such a set.
    /// </summary>
    /// <param name="accountId">
    /// The ID of the account.
    /// </param>
    /// <param name="trackId">
    /// The ID of the track.
    /// </param>
    /// <param name="albums">
    /// Whether the albums are read; otherwise the plain playlists.
    /// </param>
    /// <param name="intent">
    /// The label of the requests.
    /// </param>
    /// <param name="token">
    /// Cancels the requests.
    /// </param>
    /// <returns>
    /// The sets of that page; none when the account has no such set or is gone.
    /// </returns>
    internal async Task<IReadOnlyList<SoundCloudPlaylist>> SetsWithAsync(string accountId, string trackId, bool albums, OutboundIntent intent, CancellationToken token)
    {
        var (account, track) = (Check(accountId), long.Parse(Check(trackId), CultureInfo.InvariantCulture));
        return await RecordAsync(async () =>
        {
            var deadline = client.Deadline(client.Tuning.LongTime);
            var next = $"users/{account}/{(albums ? "albums" : "playlists_without_albums")}?limit={client.Tuning.PageSize}&offset=0&linked_partitioning=1";
            for (var page = 0; next is not null && page < MaxReleasePages; page++)
            {
                SoundCloudPage<SoundCloudPlaylist> answer;
                try
                {
                    answer = SoundCloudParser.Page(await client.GetAsync(next, intent, deadline, token).ConfigureAwait(false), SoundCloudParser.Playlist);
                }
                catch (SoundCloudException exception) when (exception.Error == SoundCloudError.NotFound)
                {
                    break;
                }

                if (answer.Items.Where(set => set.TrackCount > 1 && set.Tracks.Any(item => item.Id == track)).ToList() is { Count: > 0 } found)
                    return found;
                next = answer.HasMore ? answer.NextHref : null;
            }

            return (IReadOnlyList<SoundCloudPlaylist>)[];
        }).ConfigureAwait(false);
    }

    private async Task<IReadOnlyList<SoundCloudPlaylist>> WholeAsync(IReadOnlyList<SoundCloudPlaylist> releases, OutboundIntent intent,
        DateTimeOffset deadline, CancellationToken token)
    {
        var stubs = releases.SelectMany(r => r.Tracks).Where(t => t.IsStub).Select(t => t.Id).Distinct().Take(MaxLookups).ToList();
        if (stubs.Count == 0)
            return releases;
        var found = new Dictionary<long, SoundCloudTrack>();
        foreach (var part in stubs.Chunk(50))
        {
            var json = await client.GetAsync("tracks?ids=" + string.Join("%2C", part.Select(i => i.ToString(CultureInfo.InvariantCulture))),
                intent, deadline, token).ConfigureAwait(false);
            foreach (var track in SoundCloudParser.Tracks(json))
                found[track.Id] = track;
        }

        return releases.Select(r => r with { Tracks = r.Tracks.Select(t => t.IsStub && found.TryGetValue(t.Id, out var whole) ? whole : t).ToList() })
            .ToList();
    }

    // The releases of an account are few: every page is followed, in order, without a release twice.
    private async Task<IReadOnlyList<SoundCloudPlaylist>> ReleasesAsync(string first, OutboundIntent intent, DateTimeOffset deadline, CancellationToken token)
    {
        var releases = new List<SoundCloudPlaylist>();
        var seen = new HashSet<long>();
        string? next = first;
        for (var page = 0; next is not null && page < MaxReleasePages; page++)
        {
            var answer = SoundCloudParser.Page(await client.GetAsync(next, intent, deadline, token).ConfigureAwait(false), SoundCloudParser.Playlist);
            releases.AddRange(answer.Items.Where(r => seen.Add(r.Id)));
            next = answer.HasMore ? answer.NextHref : null;
        }

        return releases;
    }

    private const int MaxReleasePages = 20;

    private async Task<T> RecordAsync<T>(Func<Task<T>> operation)
    {
        try
        {
            var result = await operation().ConfigureAwait(false);
            await client.RecordAsync(null).ConfigureAwait(false);
            return result;
        }
        catch (SoundCloudException ex)
        {
            await client.RecordAsync(ex.Error).ConfigureAwait(false);
            throw;
        }
        catch (SoundCloudFormatException)
        {
            await client.RecordAsync(SoundCloudError.Broken).ConfigureAwait(false);
            throw;
        }
    }

    private static SoundCloudPage<SoundCloudTrack> Tracks(string json)
    {
        var page = SoundCloudParser.Page(json, SoundCloudParser.Track);
        return page with { Items = page.Items.Where(t => !t.IsStub).ToList() };
    }

    private string Check(string accountId)
    {
        if (!IsEnabled)
            throw new SoundCloudException(SoundCloudError.Disabled, "service_disabled");
        return long.TryParse(accountId, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0
            ? id.ToString(CultureInfo.InvariantCulture)
            : throw new SoundCloudException(SoundCloudError.NotFound, "bad_account_id");
    }
}
