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
/// The address of the APK.
/// </param>
/// <param name="Size">
/// The size of the APK in bytes.
/// </param>
/// <param name="Sha256">
/// The SHA-256 of the APK as GitHub computed it, in lower-case hex.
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
    /// The description of the newest release.
    /// </summary>
    internal static Uri Latest { get; } = new($"https://api.github.com/repos/{Repository}/releases/latest");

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
    /// The name of the package of a version, in the release and on the phone.
    /// </summary>
    /// <param name="version">
    /// The version.
    /// </param>
    /// <returns>
    /// The file name.
    /// </returns>
    internal static string FileName(Version version) => $"PocketMusic-{version}.apk";

    /// <summary>
    /// The version a package on the phone is named after.
    /// </summary>
    /// <param name="fileName">
    /// The file name.
    /// </param>
    /// <returns>
    /// The version, or <see langword="null"/> when the file is no package.
    /// </returns>
    internal static Version? VersionOf(string fileName) =>
        fileName.StartsWith("PocketMusic-", StringComparison.Ordinal) && fileName.EndsWith(".apk", StringComparison.Ordinal)
            ? ParseVersion(fileName["PocketMusic-".Length..^".apk".Length]) : null;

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
        path.Split('/') is ["", var owner, var name, "releases", "download", ['v', .. var tag], var file]
        && $"{owner}/{name}" == Repository && ParseVersion(tag) is { } version && file == FileName(version);

    /// <summary>
    /// Reads the answer of GitHub.
    /// </summary>
    /// <param name="json">
    /// The answer.
    /// </param>
    /// <returns>
    /// The release.
    /// </returns>
    /// <exception cref="InvalidDataException">
    /// The answer names no version, no package or no hash of it.
    /// </exception>
    internal static AppRelease Parse(ReadOnlyMemory<byte> json)
    {
        using var document = JsonDocument.Parse(json);
        var release = document.RootElement;
        if (Text(release, "tag_name") is not ['v', .. var tag] || ParseVersion(tag) is not { } version ||
            !release.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("The release has no version.");

        var name = FileName(version);
        var address = string.Create(CultureInfo.InvariantCulture, $"https://github.com/{Repository}/releases/download/v{version}/{name}");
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

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    [GeneratedRegex(@"^(0|[1-9][0-9]{0,3})(\.(0|[1-9][0-9]?)){2}\z")]
    private static partial Regex VersionPattern();

    [GeneratedRegex(@"^sha256:[0-9a-f]{64}\z")]
    private static partial Regex DigestPattern();
}
