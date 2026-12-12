using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.VisualTree;
using PocketMusic.Core.Sources.Imports;
using PocketMusic.Core.Text;
using PocketMusic.DesignSystem;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Player;
using PocketMusic.Resources;
using PocketMusic.Settings;
using PocketMusic.Shell;
using PocketMusic.Texts;

namespace PocketMusic.Imports;

public sealed class AccountTransferView : UserControl
{
    private readonly AccountTransferViewModel _model;
    private readonly AccountTransferRef _target;
    private readonly INavigator _navigator;
    private readonly SnackbarQueue? _messages;
    private readonly StackPanel _body = new() { Margin = new Thickness(16, 8, 16, 24), Spacing = 8 };
    private readonly StackPanel _footer = new() { Margin = new Thickness(16, 12, 16, 8), Spacing = 6 };
    private readonly Button _apply;
    private readonly TextBlock _hint;
    private bool _initialized;
    private bool _sharedChoiceMade;

    public AccountTransferView(AccountTransferViewModel model, AccountTransferRef target, INavigator navigator, SnackbarQueue? messages = null)
    {
        _model = model;
        _target = target;
        _navigator = navigator;
        _messages = messages;
        DataContext = model;
        _apply = Action("TransferApply", "", () => _ = model.ApplyAsync(), "primary");
        _hint = SettingsLayout.Text("", "Subhead");
        _hint.Name = "TransferApplyHint";
        var scroll = new ScrollViewer { Content = _body };
        ScrollIndicator.ShowWhileScrolling(scroll);
        DockPanel.SetDock(_footer, Dock.Bottom);
        Content = SettingsLayout.PageWithContent(AccountTransferTexts.Transfer, new DockPanel { Children = { _footer, scroll } });
        model.PropertyChanged += (_, change) =>
        {
            if (change.PropertyName is nameof(model.SelectionCount) or nameof(model.CanApply) or nameof(model.Questions))
                UpdateApply();
            else if (change.PropertyName == nameof(model.Progress))
            {
                if (_body.Children.OfType<ProgressBar>().FirstOrDefault() is { } progress)
                    progress.Value = model.Progress;
            }
            else if (change.PropertyName is nameof(model.Phase) or nameof(model.Message) or nameof(model.Plan)
                or nameof(model.Past) or nameof(model.Interrupted) or nameof(model.SearchNote))
                Render();
        };
        AttachedToVisualTree += (_, _) =>
        {
            model.AttachPicker(TopLevel.GetTopLevel(this));
            if (model.Phase == AccountTransferPhase.Intro)
                _ = model.LoadPastAsync();
            if (_initialized)
                return;
            _initialized = true;
            if (!target.SharedChoice && model.Choice is { } file)
                _ = model.ReadAsync(file);
            else if (target.SharedChoice && model.Choice is { } shared)
            {
                Render();
                if (Sheets is { } host)
                    ShowSharedChoice(host, shared);
            }
        };
        DetachedFromVisualTree += (_, _) =>
        {
            if (model.Phase == AccountTransferPhase.Reading)
                model.Cancel();
            else if (model.Phase != AccountTransferPhase.Applying)
                model.ReleaseChoice();
        };
        Render();
    }

    private SheetHost? Sheets => this.FindAncestorOfType<SheetHost>();

    private void ShowSharedChoice(SheetHost host, HistoryFileChoice shared)
    {
        var sheet = new BottomSheet(PlayerSheets.Header("Импорт выгрузок"), SharedActions(shared, () => host.TryCloseTop()));
        void Closed(BottomSheet closed)
        {
            if (closed != sheet)
                return;
            host.Closed -= Closed;
            if (!_sharedChoiceMade)
            {
                _model.ReleaseChoice();
                this.FindAncestorOfType<ShellView>()?.HandleBack();
            }
        }
        host.Closed += Closed;
        host.Show(sheet);
    }

    private StackPanel SharedActions(HistoryFileChoice shared, Action close)
    {
        var actions = new StackPanel();
        actions.Children.Add(new SettingsRow(AccountTransferTexts.Transfer, Strings.SettingsOpen, () =>
        {
            _sharedChoiceMade = true;
            close();
            _ = _model.ReadAsync(shared);
        }));
        actions.Children.Add(new SettingsRow(AccountTransferTexts.History, Strings.SettingsOpen, () =>
        {
            _sharedChoiceMade = true;
            close();
            OpenHistory();
        }));
        return actions;
    }

    private void Render()
    {
        _body.Children.Clear();
        _footer.Children.Clear();
        switch (_model.Phase)
        {
            case AccountTransferPhase.Intro:
                Intro();
                break;
            case AccountTransferPhase.Reading:
                var progress = new ProgressBar { Name = "TransferProgress", Minimum = 0, Maximum = 100, Value = _model.Progress };
                AutomationProperties.SetName(progress, "Читаем архив");
                _body.Children.AddRange([SettingsLayout.Text("Читаем архив"), progress,
                    Action("TransferCancelRead", "Отменить", Cancel)]);
                break;
            case AccountTransferPhase.Preview:
                Preview();
                break;
            case AccountTransferPhase.Applying:
                _body.Children.AddRange([SettingsLayout.Text("Переносим библиотеку"), new ProgressBar { IsIndeterminate = true }]);
                break;
            case AccountTransferPhase.Result:
                Result();
                break;
            case AccountTransferPhase.Error:
                _body.Children.Add(SettingsLayout.Text(_model.Message, "Headline"));
                if (_model.Report is { } report)
                    _body.Children.Add(ReportButton(report));
                if (_model.OtherSource is { } source)
                    _body.Children.Add(Action("TransferOther", "Перенести из " + AccountTransferService.SourceName(source),
                        () => _ = _model.SwitchSourceAsync()));
                if (_model.CanUseHistory)
                    _body.Children.Add(Action("TransferOpenHistory", AccountTransferTexts.History, OpenHistory));
                _body.Children.Add(Action("TransferPickAgain", "Выбрать другой файл", () => _ = _model.PickAsync()));
                break;
        }
        UpdateApply();
    }

    private void Intro()
    {
        if (_model.Interrupted)
            _body.Children.Add(new SettingsRow(AccountTransferTexts.Interrupted, Strings.SettingsOpen, () =>
            {
                _model.DismissInterrupted();
                _ = _model.PickAsync();
            }));
        if (_model.Message.Length > 0)
            _body.Children.Add(SettingsLayout.Text(_model.Message));
        if (!_sharedChoiceMade && _target.SharedChoice)
        {
            if (Sheets is null && _model.Choice is { } shared)
                _body.Children.Add(SharedActions(shared, () => { }));
            return;
        }
        if (_target.Source is null)
        {
            _body.Children.Add(new SettingsRow(AccountTransferTexts.Spotify, Strings.SettingsOpen,
                () => _navigator.Open(new AccountTransferRef("spotify"))));
            _body.Children.Add(new SettingsRow(AccountTransferTexts.Takeout, Strings.SettingsOpen,
                () => _navigator.Open(new AccountTransferRef("youtube_music"))) { Description = AccountTransferTexts.TakeoutGaps });
            _body.Children.Add(new SettingsRow(AccountTransferTexts.Vk, Strings.SettingsOpen,
                () => _navigator.Open(new AccountTransferRef("vk"))));
        }
        else
        {
            var vk = _target.Source == "vk";
            var spotify = _target.Source == "spotify";
            _body.Children.Add(SettingsLayout.Heading(vk ? AccountTransferTexts.Vk : spotify ? AccountTransferTexts.Spotify : AccountTransferTexts.Takeout, "Headline", 2));
            _body.Children.Add(SettingsLayout.Text(vk ? AccountTransferTexts.VkHelp : spotify ? AccountTransferTexts.SpotifyHelp : AccountTransferTexts.TakeoutHelp));
            if (!spotify && !vk)
                _body.Children.Add(SettingsLayout.Text(AccountTransferTexts.TakeoutGaps, "Subhead"));
            _body.Children.Add(Action("TransferPick", "Выбрать архив", () => _ = _model.PickAsync(), "primary"));
        }
        if (_model.Past.Count > 0)
        {
            _body.Children.Add(SettingsLayout.Heading("Прошлые переносы", "Headline", 2));
            foreach (var past in _model.Past)
            {
                var title = AccountTransferService.SourceName(past.Source) + " · " +
                    DateTimeOffset.FromUnixTimeMilliseconds(past.CreatedAt).ToLocalTime().ToString("dd.MM.yyyy · HH:mm");
                _body.Children.Add(new SettingsRow(title, AccountTransferTexts.RemoveImport, () => _ = ConfirmRemovalAsync(past))
                { Description = AccountTransferTexts.ResultCounts(past.Counts) });
            }
        }
    }

    private void Preview()
    {
        if (_model.Plan is not { } plan)
            return;
        var summary = SettingsLayout.Text(AccountTransferTexts.Summary(plan.Numbers(), plan.Export.Kind));
        summary.Name = "TransferSummary";
        _body.Children.Add(summary);
        if (plan.Export.Kind == ExportArchiveKind.VkArchive)
        {
            _body.Children.Add(SettingsLayout.Text(AccountTransferTexts.VkGaps, "Subhead"));
            AddReport();
        }
        if (plan.Export.Podcasts > 0)
            _body.Children.Add(SettingsLayout.Text("Пропущено: " + new RuPlural("подкаст", "подкаста", "подкастов").Count(plan.Export.Podcasts)));
        if (plan.Export.Kind == ExportArchiveKind.Takeout)
            _body.Children.Add(SettingsLayout.Text(AccountTransferTexts.TakeoutGaps, "Subhead"));
        if (plan.Export.HasHistory)
            _body.Children.Add(new SettingsRow(AccountTransferTexts.HistoryNotice, Strings.SettingsOpen, OpenHistory));
        if (!_model.HasChoices)
        {
            _body.Children.Add(SettingsLayout.Text(AccountTransferTexts.NothingNew, "Headline"));
            _body.Children.Add(Action("TransferCancel", "Отмена", Cancel));
            return;
        }

        _body.Children.Add(ToggleRow(AccountTransferTexts.Heart, _model.Hearts, checkedValue => _model.Hearts = checkedValue));
        _body.Children.Add(ToggleRow(AccountTransferTexts.Wishlist, _model.Wishlist, checkedValue => _model.Wishlist = checkedValue));
        var activeLists = plan.Playlists.Select(list => (List: list, Rows: list.Rows())).ToArray();
        var playlistOptions = activeLists.Where(item => item.List.RequiresAnswer || item.List.HasBindingChange || item.Rows.Any(row => row.State == TransferRowState.New)
            || AccountTransferViewModel.IsEmptyCandidate(item.List) && !item.List.WasRemoved).ToArray();
        AddGroup("Плейлисты", playlistOptions.Select(item => (Func<Control>)(() => PlaylistRow(item.List, item.Rows))).ToArray());
        ItemGroup("saved_track", plan.Export.Kind switch
        {
            ExportArchiveKind.Takeout => "Сохранённые песни",
            ExportArchiveKind.VkArchive => "Мои аудиозаписи",
            _ => "Сохранённые треки",
        });
        ItemGroup("album", "Альбомы");
        ItemGroup("artist", plan.Export.Kind == ExportArchiveKind.Takeout ? "Исполнители и каналы" : "Исполнители");
        PreviousGroup(TransferRowState.Skipped, AccountTransferTexts.PreviouslySkipped);
        PreviousGroup(TransferRowState.Removed, AccountTransferTexts.PreviouslyRemoved);
        _footer.Children.AddRange([_hint, _apply, Action("TransferCancel", "Отмена", Cancel)]);

        void ItemGroup(string kind, string title) => AddGroup(title, plan.Items.Where(item => item.Kind == kind && item.State == TransferRowState.New)
            .Select(item => (Func<Control>)(() => ItemRow(item))).ToArray());

        void PreviousGroup(TransferRowState state, string title)
        {
            var rows = plan.Items.Where(item => item.State == state).Select(item => (Func<Control>)(() => ItemRow(item))).ToList();
            foreach (var item in activeLists)
            {
                if (state == TransferRowState.Removed && AccountTransferViewModel.IsEmptyCandidate(item.List) && item.List.WasRemoved)
                    rows.Add(() => PlaylistRow(item.List, item.Rows));
                rows.AddRange(item.Rows.Where(row => row.State == state)
                    .Select(row => (Func<Control>)(() => TrackRow(row, item.List.Title))));
            }
            AddGroup(title, rows);
        }
    }

    private void AddGroup(string title, IReadOnlyList<Func<Control>> rows)
    {
        if (rows.Count == 0)
            return;
        var section = new StackPanel();
        _body.Children.Add(section);
        var visible = new StackPanel { IsVisible = rows.Count <= 5 };
        var count = rows.Count;
        SettingsRow header = null!;
        header = new SettingsRow(title, activate: () =>
        {
            visible.IsVisible = !visible.IsVisible;
            AnnounceExpansion();
            if (visible.IsVisible && visible.Children.Count == 0)
                AddPage(0);
        }) { Value = RuNumber.Format(count) };
        AnnounceExpansion();
        section.Children.Add(header);

        void AnnounceExpansion()
        {
            var state = visible.IsVisible ? "развёрнуто" : "свёрнуто";
            AutomationProperties.SetName(header.FocusTarget, $"{title}, {RuNumber.Format(count)}, {state}");
        }
        section.Children.Add(visible);
        if (visible.IsVisible)
            AddPage(0);

        void AddPage(int start)
        {
            const int pageSize = 40;
            var end = Math.Min(start + pageSize, rows.Count);
            for (var index = start; index < end; index++)
                visible.Children.Add(rows[index]());
            if (end < rows.Count)
            {
                Button? more = null;
                more = Action("TransferMore", "Показать ещё", () =>
                {
                    visible.Children.Remove(more!);
                    AddPage(end);
                });
                visible.Children.Add(more);
            }
        }
    }

    private Control PlaylistRow(TransferPlaylistPlan playlist, IReadOnlyList<TransferTrackRow> rows)
    {
        var question = $"Это тот же плейлист «{playlist.Title}»?";
        var panel = new StackPanel();
        if (playlist.RequiresAnswer || playlist.Answer is not null)
            panel.Children.Add(new SettingsRow(question, Strings.SettingsOpen, () => ChoosePlaylist(playlist, question))
            {
                Description = playlist.Answer is long answer ? playlist.Alternatives.FirstOrDefault(b => b.Id == answer)?.Title
                    ?? "Новый плейлист" : "Нужен ваш выбор",
            });
        if (playlist.RequiresAnswer)
            return panel;
        if (AccountTransferViewModel.IsEmptyCandidate(playlist) || playlist.HasBindingChange)
        {
            var include = ToggleRow(playlist.Title, _model.Selected(playlist), _ => _model.Toggle(playlist));
            if (playlist.HasBindingChange)
                include.Description = "Запомнить плейлист сервиса";
            panel.Children.Add(include);
        }
        var tracks = rows.Where(row => row.State == TransferRowState.New).ToArray();
        if (tracks.Length > 0)
            panel.Children.Add(new SettingsRow(playlist.Title, Strings.SettingsOpen, () => ShowTrackRows(playlist.Title, tracks))
                { Value = RuPlural.Track.Count(tracks.Length) });
        return panel;
    }

    private void ShowTrackRows(string title, IReadOnlyList<TransferTrackRow> rows)
    {
        var list = new RowListBox
        {
            Name = "TransferPlaylistRows",
            MaxHeight = 440,
            ItemsSource = rows,
            ItemTemplate = new Avalonia.Controls.Templates.FuncDataTemplate<TransferTrackRow>((row, _) => row is null ? null : TrackRow(row, null)),
        };
        Sheets?.Show(new BottomSheet(PlayerSheets.Header(title), list));
    }

    private Control TrackRow(TransferTrackRow row, string? playlist)
    {
        var toggle = ToggleRow(row.Title, _model.Selected(row), _ => _model.Toggle(row));
        toggle.Description = string.Join(" · ", new[] { playlist, row.Artist, MatchStatus(row.Match) }
            .Where(part => !string.IsNullOrEmpty(part)));
        AddReview(toggle, row.Match);
        return toggle;
    }

    private Control ItemRow(TransferItemRow item)
    {
        if (item.Choices is { } choices)
            return new SettingsRow("Проверьте альбом · " + item.Title, Strings.SettingsOpen, () => ChooseAlbum(item, choices))
            { Description = item.Artist, Value = _model.HasAlbumChoice(item) ? "Издание выбрано" : null };
        var row = ToggleRow(item.Title, _model.Selected(item), _ => _model.Toggle(item));
        row.Description = item.Kind switch
        {
            "artist" when item.LocalId is null && _model.Source == "youtube_music" => "канал YouTube",
            "artist" => item.LocalId is null ? "нет в коллекции" : "в коллекции",
            "album" => item.Artist + " · " + (item.LocalId is null ? "нет в коллекции" : "в коллекции"),
            _ when item.Match is { } trackMatch => string.Join(" · ", new[] { item.Artist, MatchStatus(trackMatch) }
                .Where(part => part.Length > 0)),
            _ => item.Artist,
        };
        if (item.Match is { } match)
            AddReview(row, match);
        return row;
    }

    private static string MatchStatus(PlannedPair match) => match.Shown switch
    {
        MatchBand.Found => "в коллекции",
        MatchBand.Review => "нужно проверить",
        _ => "нет в коллекции",
    };

    private void AddReview(SettingsRow row, PlannedPair match)
    {
        if (match.Band != MatchBand.Review)
            return;
        row.SetAction(Action("TransferReviewTrack", "Проверьте", () =>
        {
            if (Sheets is not { } host)
                return;
            var options = new StackPanel { Children =
            {
                SettingsLayout.Text("Из архива · " + match.Title),
                SettingsLayout.Text("В коллекции · " + match.Candidate),
                new SettingsRow("Это он", Strings.SettingsOpen, () => Answer(true)),
                new SettingsRow("Не он", Strings.SettingsOpen, () => Answer(false)),
            } };
            host.Show(new BottomSheet(PlayerSheets.Header("Проверьте трек"), options));
            void Answer(bool accepted)
            {
                host.TryCloseTop();
                _model.AnswerTrack(match, accepted);
            }
        }));
    }

    private void ChoosePlaylist(TransferPlaylistPlan playlist, string question, bool all = false)
    {
        if (Sheets is not { } host)
            return;
        var body = new StackPanel();
        var options = all ? playlist.Alternatives : playlist.Candidates;
        foreach (var candidate in options)
            body.Children.Add(new SettingsRow(candidate.Title, Strings.SettingsOpen, () => Choose(candidate.Id)));
        if (!all)
            body.Children.Add(new SettingsRow("Выбрать другой…", Strings.SettingsOpen, () => ChoosePlaylist(playlist, question, true)));
        body.Children.Add(new SettingsRow("Нет, новый плейлист", Strings.SettingsOpen, () => Choose(0)));
        host.Show(new BottomSheet(PlayerSheets.Header(question), new ScrollViewer { Content = body, MaxHeight = 460 }));

        void Choose(long id)
        {
            if (!_model.ChoosePlaylist(playlist, id))
            {
                if (body.Children.OfType<TextBlock>().FirstOrDefault() is null)
                    body.Children.Add(SettingsLayout.Text("Этот плейлист уже выбран"));
                return;
            }
            host.TryCloseTop();
            Render();
        }
    }

    private void ChooseAlbum(TransferItemRow item, IReadOnlyList<TransferLocalChoice> choices)
    {
        if (Sheets is not { } host)
            return;
        var body = new StackPanel();
        foreach (var choice in choices)
            body.Children.Add(new SettingsRow(choice.Title, Strings.SettingsOpen, () => Choose(choice.Id)));
        body.Children.Add(new SettingsRow("Не отмечать", Strings.SettingsOpen, () => Choose(null)));
        host.Show(new BottomSheet(PlayerSheets.Header("Проверьте альбом"), body));
        void Choose(long? id)
        {
            host.TryCloseTop();
            _model.ChooseAlbum(item, id);
            Render();
        }
    }

    private async Task ConfirmRemovalAsync(PastTransfer past)
    {
        if (Sheets is not { } host)
            return;
        if (await _model.PreviewRemovalAsync(past.Batch) is not { } counts)
            return;
        host.Show(RemovalSheet(counts, () =>
        {
            host.TryCloseTop();
            _ = _model.RemoveAsync(past.Batch);
        }, () => host.TryCloseTop()));
    }

    internal static BottomSheet RemovalSheet(TransferRemoval counts, Action remove, Action cancel)
    {
        var removed = $"Будут удалены · {RuPlural.Playlist.Count(counts.Playlists)} · "
            + $"{new RuPlural("строка", "строки", "строк").Count(counts.Rows)} · отметок «Любимое» {counts.Hearts} · "
            + $"пометок альбомов {counts.AlbumMarks} · исполнителей {counts.Artists} · записей желаемого {counts.Wishes}";
        var kept = $"Останутся · {RuPlural.Playlist.Count(counts.KeptPlaylists)} с другими строками · "
            + $"записей желаемого {counts.KeptWishes} · подписок {counts.Subscriptions} · скачанные файлы и текущие загрузки";
        return new BottomSheet(PlayerSheets.Header(AccountTransferTexts.RemoveImport),
            new StackPanel { Spacing = 8, Children = { SettingsLayout.Text(removed), SettingsLayout.Text(kept) } },
            new StackPanel { Children = { Action("TransferConfirmRemove", "Удалить", remove, "primary"), Action("TransferKeep", "Отмена", cancel) } });
    }

    private void AddReport()
    {
        if (_model.Report is not { } report)
            return;
        if (report.Details.Count == 0)
        {
            _body.Children.Add(ReportButton(report));
            return;
        }
        var label = AccountTransferTexts.Skipped(report.Pages, report.Rows);
        _body.Children.Add(new SettingsRow(label, Strings.SettingsOpen, () =>
        {
            var lines = report.Details.Select(detail => $"{detail.Page} · {detail.Reason} · строк {detail.Rows}");
            Sheets?.Show(new BottomSheet(PlayerSheets.Header(label), SettingsLayout.Text(string.Join("\n", lines)),
                ReportButton(report)));
        }));
    }

    private Button ReportButton(VkArchiveReport report) => Action("VkReport", AccountTransferTexts.Structure, () =>
    {
        var text = SettingsLayout.Text(report.Structure, "Subhead");
        text.FontFamily = new Avalonia.Media.FontFamily("monospace");
        Sheets?.Show(new BottomSheet(PlayerSheets.Header(AccountTransferTexts.Structure), text,
            Action("VkCopy", "Скопировать", () => _ = CopyAsync(report.Structure))));
    });

    private async Task CopyAsync(string structure)
    {
        try
        {
            if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
            {
                await clipboard.SetTextAsync(structure);
                _messages?.Show(new SnackbarMessage("Скопировано"));
                return;
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // Clipboard access may be withdrawn when the application loses focus.
        }
        _messages?.Show(new SnackbarMessage("Не удалось скопировать"));
    }

    private void Result()
    {
        var counts = _model.Result?.Counts ?? new();
        _body.Children.Add(SettingsLayout.Heading("Перенос завершён", "Headline", 2));
        _body.Children.Add(SettingsLayout.Text(AccountTransferTexts.ResultCounts(counts, includeSkipped: false)));
        if (_model.Result?.Source == "vk")
        {
            _body.Children.Add(SettingsLayout.Text("Другие разделы архива не открывались", "Subhead"));
            AddReport();
            if (counts.Wishes > 0)
            {
                var find = Action("TransferFind", HistoryImportTexts.FindMissing(counts.Wishes), () => _ = _model.FindMissingAsync());
                find.IsEnabled = _model.SearchNote != HistoryImportTexts.SearchingCopy;
                _body.Children.Add(find);
                if (_model.SearchNote.Length > 0)
                    _body.Children.Add(SettingsLayout.Text(_model.SearchNote));
            }
        }
        if (counts.Artists > 0)
            _body.Children.Add(new SettingsRow($"Исполнители ({RuNumber.Format(counts.Artists)})", Strings.SettingsOpen,
                () => _navigator.Open(new TransferredArtistsRef())));
        _body.Children.Add(Action("TransferDone", "Готово", Cancel, "primary"));
    }

    private void UpdateApply()
    {
        var title = $"Перенести ({RuNumber.Format(_model.SelectionCount)})";
        _apply.Content = title;
        AutomationProperties.SetName(_apply, title);
        _apply.IsEnabled = _model.CanApply;
        _hint.Text = _model.Questions > 0 ? $"Ответьте на вопросы о плейлистах ({RuNumber.Format(_model.Questions)})"
            : _model.SelectionCount == 0 ? AccountTransferTexts.SelectItems : "";
        _hint.IsVisible = !string.IsNullOrEmpty(_hint.Text);
    }

    private void OpenHistory()
    {
        var target = _model.TakeHistory();
        if (_target.SharedChoice)
            this.FindAncestorOfType<ShellView>()?.HandleBack();
        if (!_navigator.Open(target))
            _model.DiscardHistory(target);
    }

    private void Cancel()
    {
        _model.Cancel();
        if (_target.File is not null)
            this.FindAncestorOfType<ShellView>()?.HandleBack();
        else if (_model.Phase != AccountTransferPhase.Reading)
        {
            _model.ReleaseChoice();
            _ = _model.LoadPastAsync();
        }
    }

    private static Button Action(string name, string label, Action click, string style = "secondary")
    {
        var button = SettingsLayout.Button(label, click, style);
        button.Name = name;
        button.HorizontalAlignment = HorizontalAlignment.Stretch;
        return button;
    }

    private static SettingsRow ToggleRow(string label, bool initial, Action<bool> toggle)
    {
        SettingsRow row = null!;
        row = new SettingsRow(label, null, () =>
        {
            row.IsOn = !row.IsOn;
            toggle(row.IsOn);
        }, "включено", "выключено") { IsOn = initial };
        return row;
    }
}
