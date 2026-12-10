using System.Reflection;

namespace PocketMusic.Core.Metadata;

/// <summary>
/// The <c>User-Agent</c> of the requests to the open databases: the application, its version and the address of the project's
/// repository as the contact. Nothing about the owner goes into it.
/// </summary>
/// <param name="Version">
/// The version of the app (<c>X.Y.Z</c>).
/// </param>
/// <param name="RepositoryUrl">
/// The address of the repository.
/// </param>
public sealed record MetadataUserAgent(string Version, string RepositoryUrl)
{
    /// <summary>
    /// Creates the value from the version of the installed app and the repository address recorded in the build.
    /// </summary>
    /// <param name="version">
    /// The version of the app.
    /// </param>
    /// <returns>
    /// The user agent.
    /// </returns>
    public static MetadataUserAgent ForBuild(string version)
    {
        var url = typeof(MetadataUserAgent).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(a => a.Key == "RepositoryUrl")?.Value ?? string.Empty;
        return new MetadataUserAgent(version, url);
    }

    /// <summary>
    /// Gets the header value: <c>PocketMusic/0.3.0 ( https://example.org/repository )</c>.
    /// </summary>
    public string Value
    {
        get
        {
            var product = string.IsNullOrWhiteSpace(Version) ? "PocketMusic" : $"PocketMusic/{Version.Trim()}";
            return RepositoryUrl.Length == 0 ? product : $"{product} ( {RepositoryUrl} )";
        }
    }
}
