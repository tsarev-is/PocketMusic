using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Text;
using PocketMusic.Resources;

namespace PocketMusic.ViewModels;

/// <summary>
/// Presents the retained outbound attempts grouped by local date.
/// </summary>
public sealed partial class OutboundLogViewModel(OutboundJournal journal, TimeProvider clock, ILogger<OutboundLogViewModel> logger)
    : ObservableObject
{
    /// <summary>
    /// Screen title.
    /// </summary>
    public string Title => Strings.PrivacyLogTitle;

    /// <summary>
    /// Label for retrying a failed journal read.
    /// </summary>
    public string Retry => Strings.PrivacyRetry;

    /// <summary>
    /// Day headings and audit entries in display order.
    /// </summary>
    [ObservableProperty]
    public partial IReadOnlyList<OutboundLogRow> Rows { get; private set; } = [];

    /// <summary>
    /// Loading, empty or failure message displayed above the journal.
    /// </summary>
    [ObservableProperty]
    public partial string? Message { get; private set; } = Strings.PrivacyLoading;

    /// <summary>
    /// Whether the screen offers a retry.
    /// </summary>
    [ObservableProperty]
    public partial bool Failed { get; private set; }

    [RelayCommand]
    private async Task RefreshAsync(CancellationToken token)
    {
        Failed = false;
        try
        {
            var entries = await journal.ReadAsync(token);
            var today = TimeZoneInfo.ConvertTime(clock.GetUtcNow(), clock.LocalTimeZone).Date;
            var rows = new List<OutboundLogRow>();
            DateOnly? previousDay = null;
            foreach (var entry in entries)
            {
                var local = TimeZoneInfo.ConvertTime(entry.At, clock.LocalTimeZone);
                var day = DateOnly.FromDateTime(local.Date);
                if (day != previousDay)
                {
                    var heading = (today - local.Date).Days switch
                    {
                        0 => Strings.PrivacyToday,
                        1 => Strings.PrivacyYesterday,
                        _ => TextFormat.Current.Date(local.Date, withYear: today.Year != local.Year),
                    };
                    rows.Add(new OutboundLogRow(heading, HeadingId: $"outbound-heading-{day:yyyy-MM-dd}"));
                    previousDay = day;
                }
                rows.Add(Format(entry, local));
            }
            Rows = rows;
            Message = Rows.Count == 0 ? Strings.PrivacyEmpty : null;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception exception)
        {
            logger.LogWarning("Could not read the outbound journal ({ErrorType}).", exception.GetType().Name);
            Failed = true;
            Message = Strings.PrivacyCannotRead;
        }
    }

    internal static OutboundLogRow Format(OutboundEntry entry, DateTimeOffset local)
    {
        var operation = entry.Operation switch
        {
            OutboundOperation.SoulseekLogin => Strings.Outbound_SoulseekLogin,
            OutboundOperation.SoulseekSearch => Strings.Outbound_SoulseekSearch,
            OutboundOperation.SoulseekDownload => Strings.Outbound_SoulseekDownload,
            OutboundOperation.SoulseekShare => Strings.Outbound_SoulseekShare,
            OutboundOperation.SoulseekWishlist => Strings.Outbound_SoulseekWishlist,
            OutboundOperation.QualityUpgrade => Strings.Outbound_QualityUpgrade,
            OutboundOperation.WishlistRecheck => Texts.RecheckTexts.Operation,
            OutboundOperation.AlbumQualityCheck => Texts.AlbumQualityTexts.Operation,
            OutboundOperation.QualityReplacement => Texts.AlbumQualityTexts.ReplacementOperation,
            OutboundOperation.AcoustIdLookup => Strings.PrivacyAcoustIdLookup,
            OutboundOperation.MusicLinkResolve => Strings.Outbound_MusicLinkResolve,
            OutboundOperation.SourceSearch => Strings.PrivacySourceSearch,
            OutboundOperation.RestoredSearchArtwork => Strings.PrivacyRestoredSearchArtwork,
            OutboundOperation.ArtistCatalog => Strings.PrivacyArtistCatalog,
            OutboundOperation.CopyLookup => Strings.PrivacyCopyLookup,
            OutboundOperation.Download => Strings.PrivacyDownload,
            OutboundOperation.FileEnrichment => Strings.PrivacyFileEnrichment,
            OutboundOperation.ExtractorUpdate => Strings.PrivacyExtractorUpdate,
            OutboundOperation.AppUpdate => Strings.Updates_Title,
            OutboundOperation.Preview => Strings.PrivacyPreview,
            OutboundOperation.CoverFromSources => Strings.CoverSourcesTitle,
            OutboundOperation.NewReleases or OutboundOperation.ArtistSimilarity => Texts.FollowTexts.PrivacyNewReleases,
            OutboundOperation.DiscoveryCandidates => Texts.EditionTexts.Candidates,
            OutboundOperation.SoundModelDownload => Texts.SoundTexts.Operation,
            OutboundOperation.PodcastFeed => Strings.Outbound_PodcastFeed,
            OutboundOperation.PodcastEpisode => Strings.Outbound_PodcastEpisode,
            OutboundOperation.PodcastSearch => Strings.Outbound_PodcastSearch,
            OutboundOperation.PodcastChannelSearch => Strings.Outbound_PodcastChannelSearch,
            OutboundOperation.RadioCatalog => Texts.RadioTexts.CatalogOperation,
            OutboundOperation.NetworkTrackStream => Texts.NetworkTrackTexts.Operation,
            OutboundOperation.RadioStream => Texts.RadioTexts.StreamOperation,
            _ => entry.OperationKey ?? Strings.PrivacyUnknownOperation,
        };
        var provider = entry.Host ?? entry.ProviderName ?? entry.Provider switch
        {
            OutboundProvider.RadioBrowser => "Radio Browser",
            OutboundProvider.RadioStation => Texts.RadioTexts.StationServer,
            // The audio of a video and its cover come from the servers both services share.
            OutboundProvider.YouTubeMusic when entry.Operation == OutboundOperation.PodcastEpisode => "YouTube",
            OutboundProvider.YouTubeMusic => "YouTube Music",
            OutboundProvider.AppleMusic => "Apple Music",
            OutboundProvider.YandexMusic => Strings.Outbound_YandexMusic,
            OutboundProvider.CoverArtArchive => Strings.PrivacyCoverArtArchive,
            OutboundProvider.Lrclib => Strings.PrivacyLrclib,
            OutboundProvider.HuggingFace => "Hugging Face",
            OutboundProvider.ExtractorSite => Strings.PrivacyExtractorSite,
            null => Strings.PrivacyUnknownProvider,
            _ => entry.Provider.ToString(),
        };
        if (entry.Provider == OutboundProvider.Bandcamp)
            operation = entry.Operation switch
            {
                OutboundOperation.SourceSearch => Strings.Outbound_BandcampSearch,
                OutboundOperation.ArtistCatalog => Strings.Outbound_BandcampCatalog,
                OutboundOperation.Download => Strings.Outbound_BandcampDownload,
                OutboundOperation.Preview => Strings.Outbound_BandcampPreview,
                _ => operation,
            };
        var result = entry.Blocked ? Strings.PrivacyBlocked : entry.Cancelled ? Strings.PrivacyCancelled : entry.Ok ? Strings.PrivacySuccess : Strings.PrivacyFailed;
        var detail = entry.Detail is { Length: > 0 } subject ? " · " + subject : string.Empty;
        return new OutboundLogRow(operation, $"{provider}{detail} · {local.ToString("HH:mm", CultureInfo.InvariantCulture)} · {result}");
    }
}
