namespace PocketMusic.Core.Updates;

/// <summary>
/// What the package of this kind of installation is called. The phone and the computer have versions of their own, and one release holds
/// the packages of both when both are new, so the version stands in the name of the package.
/// </summary>
/// <param name="Extension">
/// The end of the name of the package on this device.
/// </param>
/// <param name="Ending">
/// What follows the version in the name of the package in the release.
/// </param>
public sealed record AppUpdateSource(string Extension, string Ending)
{
    /// <summary>
    /// The app of the phone.
    /// </summary>
    public static AppUpdateSource Phone { get; } = new(".apk", ".apk");

    /// <summary>
    /// The AppImage for Linux.
    /// </summary>
    public static AppUpdateSource Linux { get; } = new(".AppImage", "-x86_64.AppImage");

    /// <summary>
    /// The installer for Windows.
    /// </summary>
    public static AppUpdateSource Windows { get; } = new(".exe", "-x64-Setup.exe");

    internal static IReadOnlyList<AppUpdateSource> All { get; } = [Phone, Linux, Windows];

    internal Uri Address => ReferenceEquals(this, Phone) ? AppRelease.Latest : AppRelease.List;

    internal string FileName(Version version) => $"PocketMusic-{version}{Extension}";

    internal string AssetOf(Version version) => $"PocketMusic-{version}{Ending}";

    /// <summary>
    /// The version of a package in a release.
    /// </summary>
    /// <param name="tag">
    /// The tag of the release: <c>v</c> and the version of the phone, or <c>desktop-v</c> and the version of the computer when only that one is new.
    /// </param>
    /// <param name="asset">
    /// The name of the file.
    /// </param>
    /// <returns>
    /// The version, or <see langword="null"/> when this is no package for this kind of installation.
    /// </returns>
    internal Version? VersionOfAsset(string? tag, string? asset)
    {
        if (tag is null || asset is null || Between(asset, Ending) is not { } version)
            return null;
        if (tag == $"v{version}")
            return version;
        var isOfComputer = !ReferenceEquals(this, Phone) && (tag == $"desktop-v{version}" || (tag[0] == 'v' && AppRelease.ParseVersion(tag[1..]) is not null));
        return isOfComputer ? version : null;
    }

    internal Version? VersionOf(string fileName) => Between(fileName, Extension);

    private static Version? Between(string name, string ending) =>
        name.Length > "PocketMusic-".Length + ending.Length && name.StartsWith("PocketMusic-", StringComparison.Ordinal) && name.EndsWith(ending, StringComparison.Ordinal)
            ? AppRelease.ParseVersion(name["PocketMusic-".Length..^ending.Length]) : null;
}
