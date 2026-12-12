using System.Text.Json;
using PocketMusic.Core.Acquisition.Discography;
using PocketMusic.Core.Acquisition.Follow;
using PocketMusic.Core.Library.Data;
using PocketMusic.Tests.Acquisition;
using PocketMusic.Tests.Metadata;

namespace PocketMusic.Tests.Follow;

/// <summary>
/// The answers of MusicBrainz the checks of subscriptions read: the release groups of an artist and the editions of a group.
/// </summary>
internal static class FollowAnswers
{
    internal const string Radiohead = MusicBrainzAnswers.Radiohead;

    internal sealed record Group(string Id, string Title, string? Date, string PrimaryType = "Album", params string[] Secondary);

    internal static readonly Group OkComputer = new("group-ok", "OK Computer", "1997-05-21");
    internal static readonly Group KidA = new("group-kid", "Kid A", "2000-10-02");

    /// <summary>
    /// Answers the browse of the release groups of <paramref name="artist"/> with <paramref name="groups"/>, replacing an earlier answer.
    /// </summary>
    internal static void ReleaseGroups(FakeWeb network, IReadOnlyList<Group> groups, string artist = Radiohead) =>
        network.Json(u => u.AbsolutePath == "/ws/2/release-group" && u.Query.Contains("artist=" + artist, StringComparison.Ordinal),
            JsonSerializer.Serialize(new Dictionary<string, object>
            {
                ["release-group-count"] = groups.Count,
                ["release-group-offset"] = 0,
                ["release-groups"] = groups.Select(g => new Dictionary<string, object?>
                {
                    ["id"] = g.Id, ["title"] = g.Title, ["primary-type"] = g.PrimaryType, ["secondary-types"] = g.Secondary,
                    ["first-release-date"] = g.Date,
                }).ToList(),
            }));

    /// <summary>
    /// Answers the editions of a release group with one official edition of <paramref name="tracks"/> tracks («Track 1», 130 s each).
    /// </summary>
    internal static void Edition(FakeWeb network, Group group, int tracks = 1, string status = "Official") =>
        network.Json(u => u.AbsolutePath == "/ws/2/release" && u.Query.Contains("release-group=" + group.Id + "&", StringComparison.Ordinal),
            JsonSerializer.Serialize(new
            {
                releases = new[]
                {
                    new
                    {
                        id = "edition-" + group.Id, title = group.Title, date = group.Date, status,
                        media = new[]
                        {
                            new
                            {
                                tracks = Enumerable.Range(1, tracks).Select(i => new
                                {
                                    position = i, title = "Track " + i, length = 120_000 + i * 10_000, recording = new { id = group.Id + "-recording-" + i },
                                }),
                            },
                        },
                    },
                },
            }));

    /// <summary>
    /// The release-group browses MusicBrainz was asked.
    /// </summary>
    internal static int Browses(FakeWeb network) => network.Requests.Count(r => r.Uri.AbsolutePath == "/ws/2/release-group");

    /// <summary>
    /// Adds an artist of the library.
    /// </summary>
    internal static Task<long> ArtistAsync(LibraryDbWriter writer, string name, string? mbid = null) => writer.ExecuteAsync(c => c.Insert(
        "INSERT INTO artist(name,name_norm,sort_name,mbid) VALUES(@name,@norm,@norm,@mbid)",
        ("@name", name), ("@norm", Core.Text.NameNormalizer.Normalize(name)), ("@mbid", mbid)));
}

/// <summary>
/// A followed artist over the shared test library: the subscriptions, the check and its clock.
/// </summary>
internal sealed class FollowRig : IAsyncDisposable
{
    private FollowRig(MetadataRig metadata, FakeNetwork network)
    {
        Metadata = metadata;
        Network = network;
        Follows = new ArtistFollows(metadata.Library.Writer, metadata.Library.Time, metadata.Client);
        Check = new FollowCheck(Follows, metadata.Library.Writer, metadata.Client, metadata.Services, metadata.Library.Time, Playing, network);
    }

    internal MetadataRig Metadata { get; }
    internal FakeNetwork Network { get; }
    internal FakePlaying Playing { get; } = new();
    internal ArtistFollows Follows { get; }
    internal FollowCheck Check { get; }
    internal FakeWeb Web => Metadata.Network;
    internal Microsoft.Extensions.Time.Testing.FakeTimeProvider Time => Metadata.Library.Time;

    internal static async Task<FollowRig> CreateAsync() => new(await MetadataRig.CreateAsync(), new FakeNetwork());

    /// <summary>
    /// Follows Radiohead with its MBID and runs the first check over <paramref name="known"/>.
    /// </summary>
    internal async Task<FollowedArtist> FollowAndLearnAsync(params FollowAnswers.Group[] known)
    {
        var followed = await Follows.FollowAsync(new FollowTarget("Radiohead", Mbid: FollowAnswers.Radiohead));
        FollowAnswers.ReleaseGroups(Web, known);
        await Check.RunAsync(default);
        return followed;
    }

    /// <summary>
    /// Moves the clock past the interval of the check.
    /// </summary>
    internal void NextDay() => Time.Advance(TimeSpan.FromDays(1));

    public ValueTask DisposeAsync() => Metadata.DisposeAsync();
}
