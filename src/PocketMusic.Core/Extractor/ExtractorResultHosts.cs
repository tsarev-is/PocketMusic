using System.Text.Json;
using PocketMusic.Core.Metadata.Outbound;

namespace PocketMusic.Core.Extractor;

internal sealed class ExtractorResultHosts(OutboundOperation operation, OutboundProvider provider, IReadOnlySet<string>? selectedSites = null)
{
    internal const string Route = "PMROUTE\t";
    internal const string Redirect = "PMREDIRECT\t";

    /// <summary>
    /// Starts the line with the seconds of a <c>Retry-After</c> of the source.
    /// </summary>
    internal const string RetryAfter = "PMRETRY\t";
    internal const string AddressFields = "%(.{webpage_url,url})j";

    internal bool Allows(Uri address, bool stream) =>
        OutboundRegistry.AllowsProcessResult(operation, provider, address, stream, selectedSites);

    internal bool AllowsRedirect(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.String)
                return false;
            var value = document.RootElement.GetString();
            return Uri.TryCreate(value, UriKind.Absolute, out var address) &&
                (Allows(address, stream: false) || Allows(address, stream: true));
        }
        catch (JsonException)
        {
            return false;
        }
    }

    internal (Uri Page, Uri Stream)? ReadPair(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            return ReadAddress(root, "webpage_url", stream: false) is { } page &&
                   ReadAddress(root, "url", stream: true) is { } stream ? (page, stream) : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal bool AllowsListing(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            return AllowsListing(document.RootElement);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private bool AllowsListing(JsonElement entry)
    {
        if (entry.ValueKind == JsonValueKind.Null)
            return true;
        if (entry.ValueKind != JsonValueKind.Object)
            return false;
        var page = Text(entry, "webpage_url") ?? Text(entry, "original_url");
        var target = Text(entry, "url");
        if (page is null && target is null ||
            page is not null && !AllowsAddress(page, stream: false) ||
            target is not null && !AllowsListingTarget(target))
            return false;

        return !entry.TryGetProperty("entries", out var entries) ||
            entries.ValueKind == JsonValueKind.Array && entries.EnumerateArray().All(AllowsListing);
    }

    private bool AllowsListingTarget(string target) =>
        AllowsAddress(target, stream: false) || AllowsAddress(target, stream: true) ||
        provider is OutboundProvider.YouTube or OutboundProvider.YouTubeMusic &&
        target.Length == 11 && target.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    private bool AllowsAddress(string text, bool stream) =>
        Uri.TryCreate(text, UriKind.Absolute, out var address) && Allows(address, stream);

    private Uri? ReadAddress(JsonElement root, string name, bool stream) =>
        Uri.TryCreate(Text(root, name), UriKind.Absolute, out var address) && Allows(address, stream) ? address : null;

    private static string? Text(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.String
            ? property.GetString() : null;
}
