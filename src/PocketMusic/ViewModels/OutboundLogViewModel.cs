using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Resources;

namespace PocketMusic.ViewModels;

/// <summary>
/// Presents the retained outbound attempts grouped by local date.
/// </summary>
public sealed partial class OutboundLogViewModel(OutboundJournal journal, TimeProvider clock, ILogger<OutboundLogViewModel> logger)
    : ObservableObject
{
    private static readonly CultureInfo Russian = CultureInfo.GetCultureInfo("ru-RU");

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
                        _ => local.ToString(today.Year == local.Year ? "d MMMM" : "d MMMM yyyy", Russian),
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
            OutboundOperation.SoulseekLogin => "Soulseek: вход",
            OutboundOperation.SoulseekSearch => "Soulseek: поиск",
            OutboundOperation.SoulseekDownload => "Soulseek: загрузка",
            OutboundOperation.SoulseekShare => "Soulseek: раздача",
            OutboundOperation.SoulseekWishlist => "Список желаний Soulseek",
            OutboundOperation.QualityUpgrade => "Улучшение копий",
            OutboundOperation.WishlistRecheck => Texts.RecheckTexts.Operation,
            OutboundOperation.AcoustIdLookup => Strings.PrivacyAcoustIdLookup,
            OutboundOperation.MusicLinkResolve => "Разбор музыкальной ссылки",
            OutboundOperation.SourceSearch => Strings.PrivacySourceSearch,
            OutboundOperation.RestoredSearchArtwork => Strings.PrivacyRestoredSearchArtwork,
            OutboundOperation.ArtistCatalog => Strings.PrivacyArtistCatalog,
            OutboundOperation.CopyLookup => Strings.PrivacyCopyLookup,
            OutboundOperation.Download => Strings.PrivacyDownload,
            OutboundOperation.FileEnrichment => Strings.PrivacyFileEnrichment,
            OutboundOperation.ExtractorUpdate => Strings.PrivacyExtractorUpdate,
            OutboundOperation.Preview => Strings.PrivacyPreview,
            OutboundOperation.CoverFromSources => Strings.CoverSourcesTitle,
            OutboundOperation.NewReleases or OutboundOperation.ArtistSimilarity => Texts.FollowTexts.PrivacyNewReleases,
            OutboundOperation.DiscoveryCandidates => Texts.EditionTexts.Candidates,
            OutboundOperation.SoundModelDownload => Texts.SoundTexts.Operation,
            OutboundOperation.PodcastFeed => "Лента подкаста",
            OutboundOperation.PodcastEpisode => "Эпизод подкаста",
            OutboundOperation.PodcastSearch => "Поиск подкастов через iTunes",
            OutboundOperation.RadioCatalog => Texts.RadioTexts.CatalogOperation,
            OutboundOperation.NetworkTrackStream => Texts.NetworkTrackTexts.Operation,
            OutboundOperation.RadioStream => Texts.RadioTexts.StreamOperation,
            _ => entry.OperationKey ?? Strings.PrivacyUnknownOperation,
        };
        var provider = entry.Host ?? entry.ProviderName ?? entry.Provider switch
        {
            OutboundProvider.RadioBrowser => "Radio Browser",
            OutboundProvider.RadioStation => Texts.RadioTexts.StationServer,
            OutboundProvider.YouTubeMusic => "YouTube Music",
            OutboundProvider.AppleMusic => "Apple Music",
            OutboundProvider.YandexMusic => "Яндекс Музыка",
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
                OutboundOperation.SourceSearch => "Bandcamp: поиск",
                OutboundOperation.ArtistCatalog => "Bandcamp: каталог",
                OutboundOperation.Download => "Bandcamp: загрузка",
                OutboundOperation.Preview => "Bandcamp: предпрослушивание",
                _ => operation,
            };
        var result = entry.Blocked ? Strings.PrivacyBlocked : entry.Cancelled ? Strings.PrivacyCancelled : entry.Ok ? Strings.PrivacySuccess : Strings.PrivacyFailed;
        var detail = entry.Detail is { Length: > 0 } subject ? " · " + subject : string.Empty;
        return new OutboundLogRow(operation, $"{provider}{detail} · {local.ToString("HH:mm", Russian)} · {result}");
    }
}
