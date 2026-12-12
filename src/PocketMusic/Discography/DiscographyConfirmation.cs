using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Acquisition.Discography;
using PocketMusic.DesignSystem;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Settings;
using PocketMusic.Resources;
using PocketMusic.Search;
using PocketMusic.Shell;
using PocketMusic.Texts;

namespace PocketMusic.Discography;

internal sealed record ConfirmationAlbum(CatalogRelease Release, DiscographyEdition? Edition, bool MissingSingles, PreparedAlbum? Prepared = null, bool Failed = false)
{
    /// <summary>
    /// The album «Дополнить альбом» completes: its copy, source and audio profile go first among the copies.
    /// </summary>
    internal PocketMusic.Core.Library.Health.AlbumCompletionTarget? Prefer { get; init; }
}

internal sealed class DiscographyConfirmationModel(DiscographyArtist artist, string? mbid, IReadOnlyList<ConfirmationAlbum> rows,
    DiscographyCatalog catalog, DiscographyDownloads downloads, bool albumOnly, ILogger<DiscographyConfirmationModel> logger) : ObservableObject
{
    private readonly List<ConfirmationAlbum> _rows = [.. rows];

    internal IReadOnlyList<ConfirmationAlbum> Rows => _rows;
    internal bool WifiOnly { get; set; } = true;
    internal bool Starting { get; private set; }
    internal long Estimate => _rows.Sum(a => a.Prepared?.Estimate ?? 0);
    internal long Shortfall => DiscographyDownloads.Shortfall(Estimate, downloads.FreeSpace);
    internal long ReserveShortfall => DiscographyDownloads.ReserveShortfall(Estimate, downloads.FreeSpace);
    internal bool CanStart => !Starting && _rows.Any(a => a.Prepared is not null) &&
        _rows.All(a => a.Prepared is not null || a.Failed) && ReserveShortfall == 0;

    internal async Task LoadAsync(CancellationToken token)
    {
        try
        {
            var batch = new List<int>();
            for (var i = 0; i < _rows.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                var row = _rows[i];
                if (row.Prepared is not null)
                    continue;
                try
                {
                    var edition = row.Edition;
                    if (edition is null)
                    {
                        var editions = await catalog.EditionsAsync(artist, row.Release, mbid, true, token);
                        edition = await catalog.SelectedEditionAsync(row.Release, editions);
                    }
                    token.ThrowIfCancellationRequested();
                    _rows[i] = row with { Edition = edition, Failed = edition is null };
                    if (edition is not null && row.MissingSingles)
                        _rows[i] = _rows[i] with { Prepared = await downloads.PrepareAsync(edition, true, token) };
                    else if (edition is not null)
                        batch.Add(i);
                }
                catch (Exception ex) when (DiscographyViewModel.IsReadFailure(ex))
                {
                    logger.LogInformation("The edition could not be prepared ({Error}).", ex.GetType().Name);
                    _rows[i] = row with { Failed = true };
                }
                OnPropertyChanged(string.Empty);
            }

            if (batch.Count == 0)
                return;
            try
            {
                var ready = await downloads.PrepareBatchAsync(artist.Name,
                    batch.Select(i => (_rows[i].Edition!, _rows[i].Release.Title)).ToList(), token);
                token.ThrowIfCancellationRequested();
                foreach (var i in batch)
                {
                    var prepared = ready[_rows[i].Edition!.Id];
                    if (_rows[i].Prefer is { } prefer)
                        prepared = prepared with { Candidates = PocketMusic.Core.Library.Health.AlbumCompletion.Prefer(prepared.Candidates, prefer), Selected = 0 };
                    _rows[i] = _rows[i] with { Prepared = prepared };
                }
            }
            catch (Exception ex) when (DiscographyViewModel.IsReadFailure(ex))
            {
                logger.LogInformation("The selected sources could not be prepared ({Error}).", ex.GetType().Name);
                foreach (var i in batch)
                    _rows[i] = _rows[i] with { Failed = true };
            }
            OnPropertyChanged(string.Empty);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    internal void Choose(int row, int candidate)
    {
        if (_rows[row].Prepared is { } album)
        {
            _rows[row] = _rows[row] with { Prepared = album with { Selected = candidate } };
            OnPropertyChanged(string.Empty);
        }
    }

    internal async Task<bool> StartAsync()
    {
        if (!CanStart)
            return false;
        Starting = true;
        OnPropertyChanged(string.Empty);
        try
        {
            return await downloads.StartAsync(artist, mbid, _rows.Select(r => r.Prepared).OfType<PreparedAlbum>().ToList(), WifiOnly, albumOnly) is not null;
        }
        catch (Exception ex) when (DiscographyViewModel.IsReadFailure(ex))
        {
            logger.LogWarning(ex, "The confirmed download could not be queued.");
            return false;
        }
        finally
        {
            Starting = false;
            OnPropertyChanged(string.Empty);
        }
    }
}

internal static class DiscographyConfirmation
{
    internal static BottomSheet Create(SheetHost host, DiscographyConfirmationModel model, INavigator? navigator, Action complete, Func<DiscographyEdition, Task>? wish = null)
    {
        var title = Ui.Text(Strings.Discography_ConfirmTitle, "Title2");
        var list = new StackPanel { Name = "DiscographySources", Spacing = 8 };
        var options = new StackPanel { Spacing = 4 };
        var total = Ui.Text("", "Subhead");
        var shortage = Ui.Text("", "Body");
        var space = Ui.Button(DiscographyText.FreeSpace, () =>
        {
            host.TryCloseTop();
            navigator?.Open(new SettingsStorageRef());
        }, "text");
        var change = Ui.Button(Strings.Discography_ChangeSelection, () => host.TryCloseTop(), "text");
        var wifi = new SettingsRow(Strings.Discography_WifiOnly, Strings.SettingsSwitch, () => model.WifiOnly = !model.WifiOnly,
            Strings.SettingsOn, Strings.SettingsOff) { Name = "DiscographyWifiOnly", IsOn = model.WifiOnly };
        wifi.FocusTarget.Name = "DiscographyWifiOnlySwitch";
        wifi.FocusTarget.AddHandler(Button.ClickEvent, (_, _) => wifi.IsOn = model.WifiOnly);
        var back = Ui.Button(Strings.Discography_Back, () => host.TryCloseTop(), "secondary");
        var start = Ui.Button(Strings.Discography_Start, () => _ = StartAsync(), "primary");
        start.Name = "DiscographyStart";
        var actions = new Grid { ColumnDefinitions = new("*,*"), ColumnSpacing = 8 };
        back.HorizontalAlignment = start.HorizontalAlignment = HorizontalAlignment.Stretch;
        actions.Place(back, 0);
        actions.Place(start, 1);
        var footer = new StackPanel { Spacing = 8, Children = { total, wifi, actions } };
        var sheet = new BottomSheet(title, new StackPanel { Spacing = 8, Children = { Ui.Text(DiscographyText.Estimates, "Subhead"), list, options } }, footer)
        {
            Name = "DiscographyConfirmation",
        };
        CancellationTokenSource? active = null;
        sheet.AttachedToVisualTree += (_, _) =>
        {
            active = new CancellationTokenSource();
            _ = model.LoadAsync(active.Token);
        };
        sheet.DetachedFromVisualTree += (_, _) =>
        {
            active?.Cancel();
            active?.Dispose();
            active = null;
        };
        ViewLifetime.Observe(sheet, model, _ => Render());
        Render();
        return sheet;

        void Render()
        {
            list.Children.Clear();
            for (var i = 0; i < model.Rows.Count; i++)
            {
                var index = i;
                var row = model.Rows[index];
                var album = row.Prepared;
                var content = new StackPanel { Spacing = 2, Children = { Ui.Text(row.Release.Title, "Headline", 2) } };
                if (album?.Candidate is { } candidate)
                {
                    content.Children.Add(Ui.Text(DiscographyText.Source(candidate), "Subhead", 2));
                    var source = new MediaCard(row.Release.Title + ", " + DiscographyText.Source(candidate))
                    {
                        Content = content, MinHeight = 48, Padding = new Thickness(12, 8),
                        HorizontalContentAlignment = HorizontalAlignment.Stretch,
                    };
                    source.Role(Button.BackgroundProperty, "Surface2");
                    source.Click += (_, _) =>
                        ShowCandidates(host, album, selected => model.Choose(index, selected),
                            () => host.Show(Create(host, model, navigator, complete, wish)));
                    list.Children.Add(source);
                    continue;
                }
                else
                {
                    var status = Ui.Text(Status(row), "Subhead");
                    status.Margin = new Thickness(0, 4);
                    content.Children.Add(status);
                    if (wish is not null && album is { Presence.Complete: false } &&
                        album.Singles is not { Count: > 0 })
                    {
                        var addWish = Ui.Button(OnlineSearchTexts.AddToWishlist, () => _ = wish(album.Edition), "secondary");
                        AutomationProperties.SetName(addWish, row.Release.Title + ", " + OnlineSearchTexts.AddToWishlist);
                        content.Children.Add(addWish);
                    }
                }
                var surface = new Border { Child = content, MinHeight = 48, CornerRadius = new CornerRadius(12), Padding = new Thickness(12, 8) };
                surface.Role(Border.BackgroundProperty, "Surface2");
                list.Children.Add(surface);
            }
            total.Text = model.Estimate > 0 ? $"~{DiscographyText.Size(model.Estimate)}" : "";
            options.Children.Clear();
            if (model.ReserveShortfall is > 0 and var required)
            {
                var missing = model.Shortfall;
                shortage.Text = missing > 0 ? DiscographyText.Shortage(missing) : Loc.Format(Strings.Discography_ShortageReserve, DiscographyText.Size(required));
                options.Children.Add(shortage);
                options.Children.Add(space);
                options.Children.Add(change);
            }
            if (model.Rows.Any(r => r.Failed))
            {
                options.Children.Add(Ui.Text(Strings.Discography_StartPrepared, "Subhead", 2));
                options.Children.Add(Ui.Button(DiscographyText.Retry, () =>
                {
                    if (active is null)
                        return;
                    active.Cancel();
                    active.Dispose();
                    active = new CancellationTokenSource();
                    _ = model.LoadAsync(active.Token);
                }, "text"));
            }
            start.IsEnabled = model.CanStart;
        }

        async Task StartAsync()
        {
            if (await model.StartAsync())
            {
                host.TryCloseTop();
                complete();
            }
            else
                Ui.Service<SnackbarQueue>()?.Show(new SnackbarMessage(Strings.Discography_StartFailed));
        }
    }

    private static string Status(ConfirmationAlbum row) => row switch
    {
        { Failed: true } => Strings.Discography_WillSkip,
        { Prepared: null } => Strings.Discography_SearchingSource,
        { Prepared.Presence.Complete: true } => Strings.Discography_AlreadyOwned,
        { Prepared.Singles.Count: > 0 } => $"YouTube Music · {DiscographyMatching.NominalFormat} · {row.Prepared.Singles.Count}/{row.Prepared.Missing.Count()}",
        { Prepared.SearchFailed: true } => Strings.Discography_SourceDown,
        _ => DiscographyText.NoSource,
    };

    internal static void ShowCandidates(SheetHost host, PreparedAlbum album, Action<int> choose, Action? back = null)
    {
        var list = new StackPanel { Spacing = 8 };
        for (var i = 0; i < album.Candidates.Count; i++)
        {
            var index = i;
            var candidate = album.Candidates[index];
            var content = new StackPanel
            {
                Children =
                {
                    Ui.Text(candidate.Copy.Title, "Headline", 2),
                    Ui.Text(DiscographyText.Source(candidate) + $" · ~{DiscographyText.Size(candidate.Estimate(album.Missing))}", "Subhead"),
                    Ui.Text(Loc.Format(Strings.Discography_DurationsAgree, candidate.DurationsMatched, candidate.Total), "Subhead"),
                },
            };
            // A folder of a peer also tells its slot or queue and its speed.
            if (candidate.Copy.Peer is { } peer)
            {
                var state = peer.State;
                var line = Ui.Text(string.Join(" · ", state.FreeSlot ? OnlineSearchTexts.FreeSlot : OnlineSearchTexts.Queue(state.QueueLength),
                    OnlineSearchTexts.Speed(state.SpeedKBps)), "Subhead");
                line.Name = "AlbumCandidatePeer";
                content.Children.Add(line);
            }

            // The whole row is pressed, in the shared row style.
            var button = new ItemSurface { Name = "AlbumCandidate", Content = content, HorizontalAlignment = HorizontalAlignment.Stretch, MinHeight = 48 };
            AutomationProperties.SetName(button, candidate.Copy.Title + ". " + DiscographyText.CandidateLine(AlbumCandidateFacts.Of(candidate, candidate.Copy.Source)));
            button.Click += (_, _) =>
            {
                choose(index);
                host.TryCloseTop();
            };
            list.Children.Add(button);
        }
        var sheet = new BottomSheet(Ui.Text(Strings.Discography_ChooseSource, "Title2"), list, Ui.Button(Strings.Discography_Back, () => host.TryCloseTop(), "text"));
        host.Show(sheet);
        if (back is not null)
        {
            void Closed(BottomSheet closed)
            {
                if (closed != sheet)
                    return;
                host.Closed -= Closed;
                back();
            }
            host.Closed += Closed;
        }
    }
}
