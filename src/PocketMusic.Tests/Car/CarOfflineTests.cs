using System.Diagnostics;
using System.Reflection;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Networking;
using PocketMusic.Core.Playback.Car;

namespace PocketMusic.Tests.Car;

/// <summary>
/// Requirement «Голос и поиск в Android Auto»: the car sends nothing.
/// </summary>
public sealed class CarOfflineTests
{
    [Test]
    public async Task BrowsingVoiceAndTheRadioSendNothingAndLeaveTheJournalAlone()
    {
        using var network = new NetworkRecorder();
        await using var rig = await CarRig.CreateAsync();
        var (album, tracks) = await rig.AlbumAsync("Гранатовый альбом", "Сплин", 5);
        for (var i = 0; i < 10; i++)
        {
            await rig.Taste.TrackAsync("Песня " + i, "Группа " + i, ["рок"]);
        }

        await rig.SavePlaceAsync(album, tracks[1], 1, 1_000);
        var journal = rig.Editions.Count("SELECT count(*) FROM outbound_log");

        foreach (var list in new[] { "root", "home", "home/continue", "playlists", "library", "library/recent", "library/artists", "library/albums", $"album:{album}" })
        {
            foreach (var node in (await rig.Tree.ChildrenAsync(list))!)
            {
                await rig.Tree.ItemAsync(node.Id.ToString());
                if (node.Artwork is { } artwork)
                {
                    Assert.That(await rig.Catalogue.CoverAsync(artwork), Is.Not.Null);
                }
            }
        }

        await rig.Tree.SearchAsync("сплин");
        Assert.That((await rig.SayAsync("Сплин")).Queue, Is.Not.Null);
        Assert.That((await rig.SayAsync("Металлика")).Error, Is.Not.Null);
        Assert.That((await rig.TouchAsync("home/radio")).Queue, Is.Not.Null);
        Assert.That((await rig.TouchAsync($"continue:album:{album}")).Queue, Is.Not.Null);

        Assert.That(network.Requests, Is.Empty);
        Assert.That(rig.Editions.Count("SELECT count(*) FROM outbound_log"), Is.EqualTo(journal));

        // The recorder does hear a request of this test.
        using var client = new HttpClient();
        Assert.That(async () => await client.GetAsync("http://127.0.0.1:1/"), Throws.InstanceOf<HttpRequestException>());
        Assert.That(network.Requests, Is.EqualTo(new[] { "http://127.0.0.1:1/" }));
    }

    [Test]
    public void NothingTheCarIsMadeOfCanReachTheNetwork()
    {
        Type[] transports = [typeof(HttpClient), typeof(HttpMessageHandler), typeof(OutboundHttpClientFactory), typeof(OutboundBoundary)];
        var seen = new HashSet<Type>();
        var found = new List<string>();
        Visit(typeof(CarBrowseTree), nameof(CarBrowseTree));
        Visit(typeof(CarPlayback), nameof(CarPlayback));

        Assert.That(found, Is.Empty);
        Assert.That(seen, Does.Contain(typeof(Core.Recommendations.RecommendationService)).And.Contain(typeof(Core.Search.SearchService).Assembly.GetType("PocketMusic.Core.Library.Data.LibraryDbWriter")));

        void Visit(Type type, string path)
        {
            if (transports.Any(t => t.IsAssignableFrom(type)) || type.Namespace?.StartsWith("System.Net", StringComparison.Ordinal) == true)
            {
                found.Add(path);
                return;
            }

            if (type.Assembly != typeof(CarBrowseTree).Assembly || !seen.Add(type))
            {
                return;
            }

            for (var level = type; level is not null && level != typeof(object); level = level.BaseType)
            {
                foreach (var field in level.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                {
                    Visit(field.FieldType, path + "." + field.Name);
                    foreach (var argument in field.FieldType.IsGenericType ? field.FieldType.GetGenericArguments() : [])
                    {
                        Visit(argument, path + "." + field.Name);
                    }
                }
            }
        }
    }

    /// <summary>
    /// Hears the real HTTP requests of the flow of one test; other tests run at the same time.
    /// </summary>
    private sealed class NetworkRecorder : IObserver<DiagnosticListener>, IObserver<KeyValuePair<string, object?>>, IDisposable
    {
        private static readonly AsyncLocal<NetworkRecorder?> Current = new();
        private readonly List<IDisposable> _subscriptions = [];
        private readonly List<string> _requests = [];

        internal NetworkRecorder()
        {
            Current.Value = this;
            _subscriptions.Add(DiagnosticListener.AllListeners.Subscribe(this));
        }

        internal string[] Requests
        {
            get
            {
                lock (_requests)
                {
                    return [.. _requests];
                }
            }
        }

        public void OnNext(DiagnosticListener value)
        {
            if (value.Name == "HttpHandlerDiagnosticListener")
            {
                _subscriptions.Add(value.Subscribe(this));
            }
        }

        public void OnNext(KeyValuePair<string, object?> value)
        {
            if (ReferenceEquals(Current.Value, this) && value.Key == "System.Net.Http.HttpRequestOut.Start" &&
                value.Value?.GetType().GetProperty("Request")?.GetValue(value.Value) is HttpRequestMessage request)
            {
                lock (_requests)
                {
                    _requests.Add(request.RequestUri!.ToString());
                }
            }
        }

        public void OnCompleted()
        {
        }

        public void OnError(Exception error)
        {
        }

        public void Dispose()
        {
            Current.Value = null;
            foreach (var subscription in _subscriptions)
            {
                subscription.Dispose();
            }
        }
    }
}
