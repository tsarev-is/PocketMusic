using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Search.Online;
using PocketMusic.Core.Sources.Links;

namespace PocketMusic.Search;

internal static class MusicLinkTexts
{
    internal const string Channel = "Исполнитель YouTube Music";
    internal const string Match = "Совпадает со ссылкой";

    internal static string ServiceName(OutboundProvider service) => service switch
    {
        OutboundProvider.YandexMusic => "Яндекс Музыка",
        OutboundProvider.AppleMusic => "Apple Music",
        OutboundProvider.YouTubeMusic => "YouTube Music",
        _ => service.ToString(),
    };

    internal static (string Header, string Detail, string? Action) Describe(MusicLinkState state)
    {
        var service = ServiceName(state.Link.Service);
        var from = state.Link.Service == OutboundProvider.YandexMusic ? "Яндекс Музыки" : service;
        var kind = state.Link.Kind switch
        {
            MusicLinkKind.Artist => "исполнитель",
            MusicLinkKind.Album => "альбом",
            MusicLinkKind.Track => "трек",
            MusicLinkKind.Playlist => "плейлист",
            _ => "ссылка",
        };
        var header = $"{service} · {kind}";
        if (state.Link.Kind == MusicLinkKind.Playlist)
            return (header, $"Плейлисты {from} по ссылке не переносятся. Найдите треки по названию", null);
        if (state.Link.Kind == MusicLinkKind.Other)
            return (header, "По этой ссылке нет трека, альбома или исполнителя", null);

        var failed = $"Не удалось прочитать ссылку {from}";
        var detail = state.Target is { } target
            ? target.Kind == MusicLinkKind.Artist || target.Artist.Length == 0 ? target.Title : $"{target.Artist} · {target.Title}"
            : "";
        return state.Status switch
        {
            MusicLinkStatus.Reading => (header, "Читаем ссылку", null),
            MusicLinkStatus.Offline => (header, "Нет сети. Проверьте подключение и нажмите «Повторить»", "Повторить"),
            MusicLinkStatus.Failed => (header, failed + ". Попробуйте ещё раз", "Повторить"),
            MusicLinkStatus.Fallback => (header, failed + ". Ищем по тексту ссылки", "Найти"),
            MusicLinkStatus.NoAlbum => (header, "Точного совпадения нет. Выберите альбом в выдаче", null),
            MusicLinkStatus.Opened when state.Link.Kind != MusicLinkKind.Artist => (header, detail, null),
            _ => (header, detail, state.Link.Kind switch
            {
                MusicLinkKind.Artist => "Открыть исполнителя",
                MusicLinkKind.Album => "Открыть альбом",
                MusicLinkKind.Short => "Прочитать ссылку",
                _ => "Найти",
            }),
        };
    }
}
