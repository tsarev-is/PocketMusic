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
    /// The description of the newest release with a package for the phone.
    /// </summary>
    internal static Uri Latest { get; } = new($"https://api.github.com/repos/{Repository}/releases/latest");

    /// <summary>
    /// The newest releases of every kind.
    /// </summary>
    internal static Uri List { get; } = new($"https://api.github.com/repos/{Repository}/releases?per_page=100");

    /// <summary>
    /// How many parts of the list are asked at most.
    /// </summary>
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

    /// <summary>
    /// Reads a version <c>X.Y.Z</c>.
    /// </summary>
    /// <param name="text">
    /// The text.
    /// </param>
    /// <returns>
    /// The version, or <see langword="null"/> for any other text.
    /// </returns>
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
        && AppUpdateSource.All.Any(source => source.VersionOfAsset(tag, file) is not null);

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
    /// The newest package; <see langword="null"/> when the list holds none of this kind.
    /// </returns>
    /// <exception cref="InvalidDataException">
    /// A single release has no package, or the package is described without its address, size or hash.
    /// </exception>
    internal static AppRelease? Parse(ReadOnlyMemory<byte> json, AppUpdateSource source)
    {
        using var document = JsonDocument.Parse(json);
        var isList = document.RootElement.ValueKind == JsonValueKind.Array;
        IEnumerable<JsonElement> releases = isList ? document.RootElement.EnumerateArray().Where(item => !IsSet(item, "draft") && !IsSet(item, "prerelease")) : [document.RootElement];
        var packages = from release in releases
                       from asset in Assets(release)
                       let tag = Text(release, "tag_name")
                       let version = source.VersionOfAsset(tag, Text(asset, "name"))
                       where version is not null
                       orderby version descending
                       select (Tag: tag, Version: version, Asset: asset);
        var newest = packages.FirstOrDefault();
        if (newest.Version is null)
            return isList ? null : throw new InvalidDataException("The release has no package.");

        var address = $"https://github.com/{Repository}/releases/download/{newest.Tag}/{source.AssetOf(newest.Version)}";
        if (Text(newest.Asset, "browser_download_url") != address || Text(newest.Asset, "digest") is not { } digest || !DigestPattern().IsMatch(digest) ||
            !newest.Asset.TryGetProperty("size", out var length) || !length.TryGetInt64(out var size) || size is <= 0 or > MaximumSize)
            throw new InvalidDataException("The package of the release is not described as expected.");
        return new AppRelease(newest.Version, new Uri(address), size, digest["sha256:".Length..]);
    }

    private static IEnumerable<JsonElement> Assets(JsonElement release) =>
        release.ValueKind == JsonValueKind.Object && release.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array ? assets.EnumerateArray() : [];

    private static bool IsSet(JsonElement element, string name) => element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    [GeneratedRegex(@"^(0|[1-9][0-9]{0,3})(\.(0|[1-9][0-9]?)){2}\z")]
    private static partial Regex VersionPattern();

    [GeneratedRegex(@"^sha256:[0-9a-f]{64}\z")]
    private static partial Regex DigestPattern();
}
