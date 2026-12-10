using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;

namespace PocketMusic.Core.Extractor;

internal sealed partial class ExtractorVersionStore(
    string root, string bundledVersion, Func<Stream> openBundled, ILogger logger,
    Action<string, string>? replace = null)
{
    public const string Zipapp = "yt-dlp";
    public const string BundledPrefix = "bundled-";
    private string PointerPath => Path.Combine(root, "active.json");
    public string Incoming => Path.Combine(root, ".incoming");
    public string Verified => Path.Combine(root, ".verified");
    public string BundledId { get; } = BundledPrefix + bundledVersion;

    [GeneratedRegex(@"\A[0-9]{4}\.[0-9]{2}\.[0-9]{2}(?:\.[0-9]{1,6})?\z", RegexOptions.CultureInvariant)]
    private static partial Regex TagPattern();

    public static bool IsTag(string value) => TagPattern().IsMatch(value);
    public static bool IsVersionId(string value) => IsTag(Describe(value).Number);

    public static ExtractorVersion Describe(string id) => id.StartsWith(BundledPrefix, StringComparison.Ordinal)
        ? new(id, id[BundledPrefix.Length..], true)
        : new(id, id, false);

    public string DirectoryOf(string id) => IsVersionId(id)
        ? Path.Combine(root, id)
        : throw new ArgumentException("Invalid extractor version ID.", nameof(id));

    public bool Exists(string id) => File.Exists(Path.Combine(DirectoryOf(id), Zipapp))
        && File.Exists(Path.Combine(DirectoryOf(id), "modules", "yt_dlp", "__init__.py"));

    public VersionPointer Read()
    {
        if (File.Exists(PointerPath))
        {
            try
            {
                using var input = File.OpenRead(PointerPath);
                if (JsonSerializer.Deserialize(input, ExtractorJsonContext.Default.VersionPointer) is { } pointer
                    && pointer.Active is not null && IsVersionId(pointer.Active)
                    && (pointer.Previous is null || IsVersionId(pointer.Previous))
                    && pointer.Rejected is not null && pointer.Attempts is not null && pointer.Successful is not null)
                {
                    return pointer;
                }
            }
            catch (JsonException)
            {
                // A damaged pointer is recoverable from the APK.
            }

            logger.LogWarning("The extractor version pointer is damaged. The bundled copy will be used.");
        }

        return new VersionPointer(BundledId, null, null, [], null, [], [], null);
    }

    public void Write(VersionPointer pointer)
    {
        var temporary = PointerPath + ".tmp";
        using (var stream = File.Create(temporary))
        {
            JsonSerializer.Serialize(stream, pointer, ExtractorJsonContext.Default.VersionPointer);
            stream.Flush(flushToDisk: true);
        }

        if (replace is null)
            File.Move(temporary, PointerPath, overwrite: true);
        else
            replace(temporary, PointerPath);
    }

    public async Task EnsureBundledAsync(IExtractorHost host, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(root);
        File.Delete(PointerPath + ".tmp");
        Delete(Incoming);
        if (Exists(BundledId))
            return;

        try
        {
            Directory.CreateDirectory(Incoming);
            await using (var source = openBundled())
            await using (var output = File.Create(Path.Combine(Incoming, Zipapp)))
            {
                await source.CopyToAsync(output, cancellationToken).ConfigureAwait(false);
            }

            await host.CompileAsync(Incoming, cancellationToken).ConfigureAwait(false);
            Install(Incoming, BundledId);
        }
        finally
        {
            Delete(Incoming);
        }
    }

    public void Install(string source, string id)
    {
        var destination = DirectoryOf(id);
        Delete(destination);
        Directory.Move(source, destination);
    }

    public string? RollbackTarget(VersionPointer pointer) =>
        pointer.Previous is { } previous && previous != pointer.Active && Exists(previous) ? previous :
        pointer.Active != BundledId && Exists(BundledId) ? BundledId : null;

    public void Collect(VersionPointer pointer, IReadOnlySet<string> held)
    {
        foreach (var directory in Directory.GetDirectories(root))
        {
            var id = Path.GetFileName(directory);
            if (IsVersionId(id) && id != pointer.Active && id != pointer.Previous && id != BundledId && !held.Contains(id))
            {
                try
                {
                    Directory.Delete(directory, recursive: true);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    logger.LogWarning("Could not remove extractor version {Version}.", id);
                }
            }
        }
    }

    public static void Delete(string directory)
    {
        if (Directory.Exists(directory))
            Directory.Delete(directory, recursive: true);
    }
}

internal sealed record ExtractionAttempt(string LinkHash, ExtractionOutcome Outcome);

internal sealed record VersionPointer(
    string Active, string? Previous, string? Apk, string[] Rejected, DateTimeOffset? ActivatedAt,
    ExtractionAttempt[] Attempts, string[] Successful, ExtractorRollback? Rollback)
{
    public VersionPointer SwitchTo(string version, string? previous, DateTimeOffset now) =>
        this with { Active = version, Previous = previous, ActivatedAt = now, Attempts = [], Rollback = null };
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(VersionPointer))]
[JsonSerializable(typeof(ExtractorCheck))]
[JsonSerializable(typeof(PythonPrefixInventory))]
internal sealed partial class ExtractorJsonContext : JsonSerializerContext;
