namespace PocketMusic.Core.Updates;

/// <summary>
/// Which releases on GitHub belong to this kind of installation, and what their package is called. The phone and the computer have
/// versions of their own; the latest release of the repository is always one of the phone.
/// </summary>
/// <param name="Tag">
/// What stands before the version in the tag.
/// </param>
/// <param name="Extension">
/// The end of the name of the package, on this device too.
/// </param>
/// <param name="Asset">
/// The name of the package in the release; <see langword="null"/> when it holds the version.
/// </param>
public sealed record AppUpdateSource(string Tag, string Extension, string? Asset = null)
{
    /// <summary>
    /// The app of the phone.
    /// </summary>
    public static AppUpdateSource Phone { get; } = new("v", ".apk");

    /// <summary>
    /// The AppImage for Linux. Its name stays the same: the file is replaced where the owner has put it.
    /// </summary>
    public static AppUpdateSource Linux { get; } = new("desktop-v", ".AppImage", "PocketMusic-x86_64.AppImage");

    /// <summary>
    /// The installer for Windows.
    /// </summary>
    public static AppUpdateSource Windows { get; } = new("desktop-v", ".exe", "PocketMusic-Setup-x64.exe");

    internal static IReadOnlyList<AppUpdateSource> All { get; } = [Phone, Linux, Windows];

    internal Uri Address => ReferenceEquals(this, Phone) ? AppRelease.Latest : AppRelease.List;

    internal string FileName(Version version) => $"PocketMusic-{version}{Extension}";

    internal string AssetOf(Version version) => Asset ?? FileName(version);

    internal Version? VersionOfTag(string? tag) =>
        tag is not null && tag.StartsWith(Tag, StringComparison.Ordinal) ? AppRelease.ParseVersion(tag[Tag.Length..]) : null;

    internal Version? VersionOf(string fileName) =>
        fileName.StartsWith("PocketMusic-", StringComparison.Ordinal) && fileName.EndsWith(Extension, StringComparison.Ordinal)
            ? AppRelease.ParseVersion(fileName["PocketMusic-".Length..^Extension.Length]) : null;
}
