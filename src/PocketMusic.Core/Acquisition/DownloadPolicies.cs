using PocketMusic.Core.Platform;

namespace PocketMusic.Core.Acquisition;

/// <summary>
/// The verdict of the file check.
/// </summary>
/// <param name="Passed">
/// Whether the file may be imported.
/// </param>
/// <param name="Code">
/// The technical code of a failure.
/// </param>
public sealed record VerificationResult(bool Passed, string? Code);

/// <summary>
/// The check of a downloaded file (the only condition of the import): it decodes, and its duration differs from the expected
/// one by no more than 3 s when the expected one is known.
/// </summary>
public static class FileVerification
{
    /// <summary>
    /// The allowed difference of durations.
    /// </summary>
    public static readonly TimeSpan Tolerance = TimeSpan.FromSeconds(3);

    /// <summary>
    /// Judges a probe.
    /// </summary>
    /// <param name="probe">
    /// What the decoder found.
    /// </param>
    /// <param name="expectedDurationMs">
    /// The duration the source announced, if any.
    /// </param>
    /// <returns>
    /// The verdict.
    /// </returns>
    public static VerificationResult Judge(MediaProbe probe, long? expectedDurationMs)
    {
        if (!probe.Decodes)
        {
            return new VerificationResult(false, probe.Code ?? "decode");
        }

        if (expectedDurationMs is { } expected && expected > 0)
        {
            if (probe.DurationMs is not { } actual)
            {
                return new VerificationResult(false, "duration_unknown");
            }

            if (Math.Abs(actual - expected) > Tolerance.TotalMilliseconds)
            {
                return new VerificationResult(false, "duration");
            }
        }

        return new VerificationResult(true, null);
    }

    /// <summary>
    /// The shortest file that may be the snippet a source gives without its subscription.
    /// </summary>
    public static readonly TimeSpan SnippetFrom = TimeSpan.FromSeconds(25);

    /// <summary>
    /// The longest file that may be the snippet a source gives without its subscription.
    /// </summary>
    public static readonly TimeSpan SnippetTo = TimeSpan.FromSeconds(35);

    /// <summary>
    /// Tells whether a file is the 30-second snippet of a longer track: it lasts 25 to 35 s and is shorter than the announced duration
    /// by more than the tolerance.
    /// </summary>
    /// <param name="probe">
    /// What the decoder found.
    /// </param>
    /// <param name="expectedDurationMs">
    /// The duration the source announced.
    /// </param>
    /// <returns>
    /// <see langword="true"/> for a snippet.
    /// </returns>
    public static bool IsSnippet(MediaProbe probe, long? expectedDurationMs) =>
        probe is { Decodes: true, DurationMs: { } actual } && expectedDurationMs is { } expected
        && actual >= SnippetFrom.TotalMilliseconds && actual <= SnippetTo.TotalMilliseconds
        && expected - actual > Tolerance.TotalMilliseconds;
}

/// <summary>
/// The space check before and during a download.
/// </summary>
public static class SpacePolicy
{
    /// <summary>
    /// The smallest reserve kept free: 500 MB.
    /// </summary>
    public const long MinimumReserve = 500L * 1000 * 1000;

    /// <summary>
    /// The size assumed for a track the source told nothing about: 10 minutes of 320 kbit/s.
    /// </summary>
    public const long UnknownTrackSize = 24L * 1000 * 1000;

    /// <summary>
    /// The bitrate used to estimate a size from a duration: 320 kbit/s.
    /// </summary>
    public const long EstimateBitrate = 320_000;

    /// <summary>
    /// Estimates the size of a track.
    /// </summary>
    /// <param name="job">
    /// The track job.
    /// </param>
    /// <returns>
    /// The announced size, or bitrate × duration, or a default.
    /// </returns>
    public static long ExpectedSize(DownloadJob job)
    {
        if ((job.BytesTotal ?? job.ExpectedSize) is { } size and > 0)
        {
            return size;
        }

        if (job.Link is { } metadata)
            return (long?)((metadata.Bitrate ?? EstimateBitrate / 1000.0) * job.ExpectedDurationMs / 8) ?? 0;
        return job.ExpectedDurationMs is { } ms and > 0 ? EstimateBitrate / 8 * ms / 1000 : UnknownTrackSize;
    }

    /// <summary>
    /// The free space a download needs: what is left to download plus max(500 MB, 10 % of the expected size).
    /// </summary>
    /// <param name="expected">
    /// Expected size of the files.
    /// </param>
    /// <param name="alreadyDownloaded">
    /// Bytes already in staging.
    /// </param>
    /// <returns>
    /// The needed free space.
    /// </returns>
    public static long Required(long expected, long alreadyDownloaded = 0)
    {
        return Math.Max(0, expected - alreadyDownloaded) + Math.Max(MinimumReserve, expected / 10);
    }

    /// <summary>
    /// Tells whether the space is enough on both volumes: the internal one with staging and the one with the collection.
    /// </summary>
    /// <param name="expected">
    /// Expected size of the files.
    /// </param>
    /// <param name="alreadyDownloaded">
    /// Bytes already in staging.
    /// </param>
    /// <param name="freeInternal">
    /// Free space of the internal volume.
    /// </param>
    /// <param name="freeCollection">
    /// Free space of the volume of the collection.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when both volumes have the space.
    /// </returns>
    public static bool IsEnough(long expected, long alreadyDownloaded, long freeInternal, long freeCollection)
    {
        // The file is downloaded into staging and then copied into the collection: each volume must hold it.
        return freeInternal >= Required(expected, alreadyDownloaded) && freeCollection >= Required(expected);
    }

    /// <summary>
    /// Tells whether a running download must stop: the free space of either volume fell below the reserve.
    /// </summary>
    /// <param name="expected">
    /// Expected size.
    /// </param>
    /// <param name="freeInternal">
    /// Free space of the internal volume now.
    /// </param>
    /// <param name="freeCollection">
    /// Free space of the collection volume now.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when the download stops with «Мало места».
    /// </returns>
    public static bool MustStop(long expected, long freeInternal, long freeCollection)
    {
        // Either volume running low stops the transfer: staging, which is filling, and the collection, which must take the copy.
        var reserve = Math.Max(MinimumReserve, expected / 10);
        return freeInternal < reserve || freeCollection < reserve;
    }
}

/// <summary>
/// The network condition the scheduled download job uses.
/// </summary>
public static class NetworkPolicy
{
    /// <summary>
    /// Chooses the network of the job: unmetered only when every runnable job waits for Wi-Fi, otherwise any network with the
    /// Wi-Fi condition checked by each job.
    /// </summary>
    /// <param name="runnable">
    /// The track jobs the executor will take.
    /// </param>
    /// <returns>
    /// The network condition.
    /// </returns>
    public static DownloadNetwork For(IReadOnlyCollection<DownloadJob> runnable)
    {
        return runnable.Count > 0 && runnable.All(j => j.WifiOnly) ? DownloadNetwork.Unmetered : DownloadNetwork.Any;
    }

    /// <summary>
    /// Tells why a job cannot use the network now.
    /// </summary>
    /// <param name="job">
    /// The job.
    /// </param>
    /// <param name="network">
    /// The network now.
    /// </param>
    /// <returns>
    /// <see cref="DownloadReason.NoNetwork"/>, <see cref="DownloadReason.WifiRequired"/> or <see cref="DownloadReason.None"/>.
    /// </returns>
    public static DownloadReason Blocker(DownloadJob job, INetworkStatus network)
    {
        if (!network.IsConnected)
        {
            return DownloadReason.NoNetwork;
        }

        // An upgrade and a nightly find wait for a network without a tariff; «Только по Wi-Fi» of its source, when it has one, holds as well.
        if ((job.IsUpgrade || job.RunsAtNight) && !network.IsTariffFree)
            return DownloadReason.WifiRequired;
        return job.WifiOnly && !network.IsUnmetered ? DownloadReason.WifiRequired : DownloadReason.None;
    }
}
