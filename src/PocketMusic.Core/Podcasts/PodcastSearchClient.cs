using System.Text.Json;
using PocketMusic.Core.Metadata.Outbound;

namespace PocketMusic.Core.Podcasts;

public sealed record PodcastHit(string Title, string Author, Uri Feed);

public sealed class PodcastSearchClient(HttpClient client, ExternalServices services, TimeProvider time)
{
    internal static string Term(string text)
    {
        var value = text.Trim();
        if (value.Length <= 200)
            return value;
        return value[..(char.IsHighSurrogate(value[199]) ? 199 : 200)].TrimEnd();
    }

    private static Uri Address(string term) =>
        new($"https://itunes.apple.com/search?term={Uri.EscapeDataString(term)}&media=podcast&entity=podcast&limit=25");

    internal static bool IsSearch(Uri uri)
    {
        if (!uri.Query.StartsWith("?term=", StringComparison.Ordinal))
            return false;
        var term = Term(Uri.UnescapeDataString(uri.Query.Split('&')[0][6..]));
        return term.Length > 0 && uri.AbsoluteUri == Address(term).AbsoluteUri;
    }

    public async Task<IReadOnlyList<PodcastHit>> FindAsync(string text, CancellationToken token)
    {
        var term = Term(text);
        if (term.Length == 0)
            return [];
        var intent = services.PodcastRequest(OutboundOperation.PodcastSearch, Address(term));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15), time);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token, deadline.Token, intent.OwnerCancellation,
            intent.AdditionalGrant!.OwnerCancellation);
        using var request = PodcastHttp.Request(intent);
        IReadOnlyList<PodcastHit>? hits = null;
        request.Options.Set(Networking.OutboundHttpClientFactory.ReadBody, async (answer, cancellation) =>
        {
            var bytes = await PodcastHttp.BytesAsync(answer.Content, 1024 * 1024, cancellation).ConfigureAwait(false);
            hits = Parse(bytes);
        });
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, stop.Token).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new InvalidDataException();
        stop.Token.ThrowIfCancellationRequested();
        return hits ?? throw new InvalidDataException();
    }

    private static IReadOnlyList<PodcastHit> Parse(byte[] bytes)
    {
        using var document = JsonDocument.Parse(bytes);
        if (document.RootElement.ValueKind != JsonValueKind.Object || !document.RootElement.TryGetProperty("results", out var results)
            || results.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException();
        var hits = new List<PodcastHit>();
        foreach (var row in results.EnumerateArray())
        {
            if (row.ValueKind == JsonValueKind.Object && PodcastHttp.Address(Field(row, "feedUrl")) is { } feed)
                hits.Add(new(Field(row, "collectionName"), Field(row, "artistName"), feed));
            if (hits.Count == 25)
                break;
        }
        return hits;
    }

    private static string Field(JsonElement row, string name) =>
        row.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.String ? field.GetString()! : "";
}
