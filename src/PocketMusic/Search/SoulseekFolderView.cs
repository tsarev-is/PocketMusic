using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Search.Online;
using PocketMusic.Core.Sources;
using PocketMusic.Core.Sources.Soulseek;
using PocketMusic.Core.Text;
using PocketMusic.DesignSystem;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Resources;
using PocketMusic.Settings;
using PocketMusic.Shell;
using PocketMusic.Texts;

namespace PocketMusic.Search;

public sealed record SoulseekFolderRef(SoulseekHit Hit) : NavRef;

internal enum SoulseekFolderStatus { Loading, Ready, Empty, Unavailable }

internal sealed class SoulseekFolderViewModel(SoulseekHit hit, SoulseekSearch search, NetworkSearchActions downloads) : ObservableObject
{
    private SoulseekFolderStatus _status;
    internal SoulseekFolderStatus Status { get => _status; private set => SetProperty(ref _status, value); }
    internal IReadOnlyList<SoulseekFile> Files { get; private set; } = [];

    internal async Task LoadAsync(CancellationToken token)
    {
        Status = SoulseekFolderStatus.Loading;
        try
        {
            var files = await search.FolderAsync(hit, token);
            token.ThrowIfCancellationRequested();
            Files = files.OrderByDescending(file => SoulseekPaths.IsAudio(file.Path)).ThenBy(file => SoulseekPaths.Parse(file).Number)
                .ThenBy(file => file.Path, StringComparer.OrdinalIgnoreCase).ToArray();
            Status = Files.Any(file => SoulseekPaths.IsAudio(file.Path)) ? SoulseekFolderStatus.Ready : SoulseekFolderStatus.Empty;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (ex is not OutOfMemoryException && !token.IsCancellationRequested)
        {
            Status = SoulseekFolderStatus.Unavailable;
        }
    }

    internal Task DownloadAsync(SoulseekFile file)
    {
        var item = hit with { File = file };
        var parsed = SoulseekPaths.Parse(file);
        var raw = new RawResult(RawKind.Track, SourceIds.Soulseek, SoulseekReference.Id(item), parsed.Title,
            parsed.Artist is { } artist ? [artist] : [], parsed.Album, parsed.DurationMs, 0.5)
        {
            Format = new(parsed.Extension, parsed.Bitrate), Url = SoulseekReference.Address(item), Soulseek = new(item, true),
        };
        return downloads.DownloadAsync(ResultNormalizer.Normalize(raw));
    }
}

internal sealed class SoulseekFolderView : UserControl
{
    internal SoulseekFolderView(SoulseekFolderViewModel model)
    {
        var body = new StackPanel { Margin = new Thickness(16, 8, 16, 24), Spacing = 4 };
        var scroll = new ScrollViewer { Content = body };
        Content = SettingsLayout.PageWithList(Strings.Search_PeerFolder, scroll);
        CancellationTokenSource? lifetime = null;
        AttachedToVisualTree += async (_, _) =>
        {
            lifetime = new();
            model.PropertyChanged += RenderChanged;
            Render();
            await model.LoadAsync(lifetime.Token);
        };
        DetachedFromVisualTree += (_, _) =>
        {
            model.PropertyChanged -= RenderChanged;
            lifetime?.Cancel();
            lifetime?.Dispose();
            lifetime = null;
        };

        async Task DownloadAsync(SoulseekFile file)
        {
            try
            {
                await model.DownloadAsync(file);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                Ui.Service<ILoggerFactory>()?.CreateLogger<SoulseekFolderView>().LogWarning(exception, "The file could not be put into the queue.");
                Ui.Service<SnackbarQueue>()?.Show(new(Strings.LibActionFailed));
            }
        }

        void RenderChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e) => Render();

        void Render()
        {
            body.Children.Clear();
            switch (model.Status)
            {
                case SoulseekFolderStatus.Loading:
                    body.Children.Add(NetworkPageParts.Notice("SoulseekFolderLoading", Icons.LibraryMusic, Strings.Soulseek_Loading, ""));
                    break;
                case SoulseekFolderStatus.Unavailable:
                    body.Children.Add(NetworkPageParts.Notice("SoulseekFolderUnavailable", Icons.LibraryMusic,
                        Strings.Soulseek_PeerUnavailable, "", Strings.Soulseek_Retry,
                        () => { if (lifetime is not null) _ = model.LoadAsync(lifetime.Token); }));
                    break;
                case SoulseekFolderStatus.Empty:
                    body.Children.Add(NetworkPageParts.Notice("SoulseekFolderEmpty", Icons.LibraryMusic, Strings.Soulseek_NoMusic, ""));
                    break;
                case SoulseekFolderStatus.Ready:
                    foreach (var file in model.Files)
                    {
                        if (!SoulseekPaths.IsAudio(file.Path))
                        {
                            body.Children.Add(new SettingsRow(SoulseekPaths.Name(file.Path)) { Value = TextFormat.Size(file.Size) });
                            continue;
                        }

                        var parsed = SoulseekPaths.Parse(file);
                        var title = parsed.Number is { } number ? $"{number}. {parsed.Title}" : parsed.Title;
                        body.Children.Add(new SettingsRow(title, activate: () => _ = DownloadAsync(file))
                        {
                            Description = TextFormat.JoinParts(parsed.Quality, TextFormat.Size(file.Size)),
                            Value = Strings.Soulseek_Download,
                        });
                    }
                    break;
            }
        }
    }
}

internal static class SoulseekResultDetails
{
    internal static string Info(SoulseekResult result)
    {
        var parsed = SoulseekPaths.Parse(result.Hit.File);
        var album = parsed.Album is { } title ? parsed.Year is { } year ? $"{title} ({year})" : title : null;
        return TextFormat.JoinParts(album, parsed.Quality, Peer(result.Hit.Peer));
    }

    internal static string Peer(SoulseekPeer peer) => (peer.FreeSlot ? Strings.Soulseek_FreeSlot
        : peer.QueueLength > 0 ? Loc.Format(Strings.Soulseek_Queue, peer.QueueLength) : Strings.Soulseek_NoFreeSlot)
        + (peer.Speed > 0 ? " · " + Loc.Format(Strings.Soulseek_Speed, Math.Max(1, peer.Speed / 1024)) : "");

    internal static void Show(SheetHost host, SoulseekResult result)
    {
        var parsed = SoulseekPaths.Parse(result.Hit.File);
        var lines = new StackPanel { Spacing = 8, Children =
        {
            SettingsLayout.Text(result.Hit.Peer.Name, "Headline"),
            SettingsLayout.Text(result.Hit.File.Path),
            SettingsLayout.Text(Info(result), "Subhead"),
        } };
        if (!result.PhrasesReceived)
            lines.Children.Add(SettingsLayout.Text(Strings.Soulseek_NoPhrases));
        if (!parsed.Recognized)
            lines.Children.Add(SettingsLayout.Text(Strings.Soulseek_TagsNotRecognized));
        if (parsed.DurationMs is null)
            lines.Children.Add(SettingsLayout.Text(Strings.Soulseek_DurationUnchecked));
        if (parsed.Suspicious)
            lines.Children.Add(SettingsLayout.Text(Strings.Soulseek_SuspiciousSizeText));
        host.Show(new BottomSheet(SettingsLayout.Heading(Strings.Search_Details), lines));
    }
}
