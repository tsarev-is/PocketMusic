using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PocketMusic.Core.Updates;

/// <summary>
/// A release of Pocket Music on GitHub with its package.
/// </summary>
/// <param name="Version">
/// The version <c>X.Y.Z</c>.
/// </param>
/// <param name="Package">
/// The address of the package.
/// </param>
/// <param name="Size">
/// The size of the package in bytes.
/// </param>
/// <param name="Sha256">
/// The SHA-256 of the package as GitHub computed it, in lower-case hex.
/// </param>
internal sealed partial record AppRelease(Version Version, Uri Package, long Size, string Sha256)
{
    /// <summary>
    /// The repository the releases come from.
    /// </summary>
    internal const string Repository = "tsarev-is/PocketMusic";

    /// <summary>
    /// A larger package is refused.
    /// </summary>
    internal const long MaximumSize = 500_000_000;

    /// <summary>
    /// The description of the newest release, always one of the phone.
    /// </summary>
    internal static Uri Latest { get; } = new($"https://api.github.com/repos/{Repository}/releases/latest");

    /// <summary>
    /// The newest releases of every kind.
    /// </summary>
    internal static Uri List { get; } = new($"https://api.github.com/repos/{Repository}/releases?per_page=100");

    /// <summary>
    /// Reads a version <c>X.Y.Z</c>.
    /// </summary>
    /// <param name="text">
    /// The text.
    /// </param>
    /// <returns>
    /// The version, or <see langword="null"/> for any other text.
    /// </returns>
    internal const int ListPages = 10;

    /// <summary>
    /// The address of a part of the list: the releases of the phone, which are more, push those of a computer to a later one.
    /// </summary>
    /// <param name="page">
    /// Its number, from one.
    /// </param>
    /// <returns>
    /// The address.
    /// </returns>
    internal static Uri Page(int page) => page == 1 ? List : new($"{List.AbsoluteUri}&page={page}");

    /// <summary>
    /// Whether an answer is a full part of the list, so that another one may follow.
    /// </summary>
    /// <param name="json">
    /// The answer.
    /// </param>
    /// <returns>
    /// <see langword="false"/> for the last part and for a single release.
    /// </returns>
    internal static bool IsFull(ReadOnlyMemory<byte> json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.ValueKind == JsonValueKind.Array && document.RootElement.GetArrayLength() >= 100;
    }

    internal static Version? ParseVersion(string? text) =>
        text is not null && VersionPattern().IsMatch(text) ? Version.Parse(text) : null;

    /// <summary>
    /// Whether a path of github.com is the package of a release of this app.
    /// </summary>
    /// <param name="path">
    /// The path of the address.
    /// </param>
    /// <returns>
    /// <see langword="true"/> for a package.
    /// </returns>
    internal static bool IsPackagePath(string path) =>
        path.Split('/') is ["", var owner, var name, "releases", "download", var tag, var file] && $"{owner}/{name}" == Repository
        && AppUpdateSource.All.Any(source => source.VersionOfTag(tag) is { } version && file == source.AssetOf(version));

    /// <summary>
    /// Reads the answer of GitHub.
    /// </summary>
    /// <param name="json">
    /// The answer: one release, or a list of them.
    /// </param>
    /// <param name="source">
    /// Whose releases count.
    /// </param>
    /// <returns>
    /// The release, the newest one of a list; <see langword="null"/> when the list holds none of this kind.
    /// </returns>
    /// <exception cref="InvalidDataException">
    /// The answer names no version, no package or no hash of it.
    /// </exception>
    internal static AppRelease? Parse(ReadOnlyMemory<byte> json, AppUpdateSource source)
    {
        using var document = JsonDocument.Parse(json);
        var release = document.RootElement;
        if (release.ValueKind == JsonValueKind.Array)
        {
            var newest = release.EnumerateArray().Where(item => !IsSet(item, "draft") && !IsSet(item, "prerelease") && source.VersionOfTag(Text(item, "tag_name")) is not null)
                .OrderByDescending(item => source.VersionOfTag(Text(item, "tag_name"))).Take(1).ToList();
            if (newest.Count == 0)
                return null;
            release = newest[0];
        }

        if (source.VersionOfTag(Text(release, "tag_name")) is not { } version ||
            !release.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("The release has no version.");

        var name = source.AssetOf(version);
        var address = string.Create(CultureInfo.InvariantCulture, $"https://github.com/{Repository}/releases/download/{source.Tag}{version}/{name}");
        foreach (var asset in assets.EnumerateArray())
        {
            if (Text(asset, "name") != name)
                continue;
            if (Text(asset, "browser_download_url") != address || Text(asset, "digest") is not { } digest || !DigestPattern().IsMatch(digest) ||
                !asset.TryGetProperty("size", out var length) || !length.TryGetInt64(out var size) || size is <= 0 or > MaximumSize)
                throw new InvalidDataException("The package of the release is not described as expected.");
            return new AppRelease(version, new Uri(address), size, digest["sha256:".Length..]);
        }

        throw new InvalidDataException("The release has no package.");
    }

    private static bool IsSet(JsonElement element, string name) => element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    [GeneratedRegex(@"^(0|[1-9][0-9]{0,3})(\.(0|[1-9][0-9]?)){2}\z")]
    private static partial Regex VersionPattern();

    [GeneratedRegex(@"^sha256:[0-9a-f]{64}\z")]
    private static partial Regex DigestPattern();
}
