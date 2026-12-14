using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Search.Online;
using PocketMusic.Core.Sources.Links;
using PocketMusic.Core.Text;
using PocketMusic.Resources;
using PocketMusic.Texts;

namespace PocketMusic.Search;

internal static class MusicLinkTexts
{
    internal static string Channel => Strings.Links_Channel;
    internal static string Match => Strings.Links_Match;

    internal static string ServiceName(OutboundProvider service) => service switch
    {
        OutboundProvider.YandexMusic => Strings.Links_YandexMusic,
        OutboundProvider.AppleMusic => "Apple Music",
        OutboundProvider.YouTubeMusic => "YouTube Music",
        _ => service.ToString(),
    };

    internal static (string Header, string Detail, string? Action) Describe(MusicLinkState state)
    {
        var service = ServiceName(state.Link.Service);
        var from = state.Link.Service == OutboundProvider.YandexMusic ? Strings.Links_FromYandexMusic : service;
        var kind = state.Link.Kind switch
        {
            MusicLinkKind.Artist => Strings.Links_KindArtist,
            MusicLinkKind.Album => Strings.Links_KindAlbum,
            MusicLinkKind.Track => Strings.Links_KindTrack,
            MusicLinkKind.Playlist => Strings.Links_KindPlaylist,
            _ => Strings.Links_KindOther,
        };
        var header = $"{service} · {kind}";
        if (state.Link.Kind == MusicLinkKind.Playlist)
            return (header, Loc.Format(Strings.Links_PlaylistNotTransferred, from), null);
        if (state.Link.Kind == MusicLinkKind.Other)
            return (header, Strings.Links_NothingToOpen, null);

        var detail = state.Target is { } target
            ? target.Kind == MusicLinkKind.Artist ? target.Title : TextFormat.JoinParts(target.Artist, target.Title)
            : "";
        return state.Status switch
        {
            MusicLinkStatus.Reading => (header, Strings.Links_Reading, null),
            MusicLinkStatus.Offline => (header, Strings.Links_Offline, Strings.Links_Retry),
            MusicLinkStatus.Failed => (header, Loc.Format(Strings.Links_FailedTryAgain, from), Strings.Links_Retry),
            MusicLinkStatus.Fallback => (header, Loc.Format(Strings.Links_FailedSearching, from), Strings.Links_Search),
            MusicLinkStatus.NoAlbum => (header, Strings.Links_NoAlbum, null),
            MusicLinkStatus.Opened when state.Link.Kind != MusicLinkKind.Artist => (header, detail, null),
            _ => (header, detail, state.Link.Kind switch
            {
                MusicLinkKind.Artist => Strings.Links_OpenArtist,
                MusicLinkKind.Album => Strings.Links_OpenAlbum,
                MusicLinkKind.Short => Strings.Links_ReadLink,
                _ => Strings.Links_Search,
            }),
        };
    }
}
