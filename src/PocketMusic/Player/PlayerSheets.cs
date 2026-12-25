using PocketMusic.Resources;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using PocketMusic.Core.Playback;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Texts;

namespace PocketMusic.Player;

/// <summary>
/// The sheets of «Сейчас играет»: the sleep timer, «О треке», the queue and «Сохранить как плейлист».
/// </summary>
internal static class PlayerSheets
{
    /// <summary>
    /// Builds the header of a sheet.
    /// </summary>
    /// <param name="text">
    /// The title.
    /// </param>
    /// <returns>
    /// A level 1 heading.
    /// </returns>
    public static TextBlock Header(string text)
    {
        var header = new TextBlock { Text = text, TextWrapping = Avalonia.Media.TextWrapping.Wrap };
        header.Classes.Add("TextTitle2");
        AutomationProperties.SetHeadingLevel(header, 1);
        return header;
    }

    /// <summary>
    /// Puts the label of a text button level with the text above it; the button itself reaches a little further to the left.
    /// </summary>
    internal static readonly Thickness LevelWithText = new(-12, 0, 0, 0);

    /// <summary>
    /// Builds a row of a sheet.
    /// </summary>
    /// <param name="label">
    /// What it says.
    /// </param>
    /// <param name="click">
    /// What it does.
    /// </param>
    /// <param name="name">
    /// Its name in the tree.
    /// </param>
    /// <param name="chosen">
    /// Whether it is the value in use.
    /// </param>
    /// <returns>
    /// The row.
    /// </returns>
    public static Button Row(string label, Action click, string? name = null, bool chosen = false)
    {
        var row = Ui.SheetRow(label, click, chosen);
        row.Name = name;
        return row;
    }

    /// <summary>
    /// Shows a sheet with a row for each choice; a choice closes the sheet first.
    /// </summary>
    /// <param name="sheets">
    /// The sheet host.
    /// </param>
    /// <param name="title">
    /// The title.
    /// </param>
    /// <param name="choices">
    /// The labels and what they do.
    /// </param>
    /// <param name="source">
    /// The control that gets the focus back.
    /// </param>
    internal static void Choices(SheetHost sheets, string title, IEnumerable<(string Label, Action Choose)> choices, Control? source = null)
    {
        var panel = new StackPanel();
        foreach (var (label, choose) in choices)
        {
            panel.Children.Add(Row(label, () =>
            {
                sheets.TryCloseTop();
                choose();
            }));
        }

        sheets.Show(new BottomSheet(Header(title), panel) { Kind = SheetKind.Menu }, source);
    }

    /// <summary>
    /// The sleep timer: «15 мин» ... «До конца трека», and «Выключить таймер» while it runs.
    /// </summary>
    /// <param name="model">
    /// «Сейчас играет».
    /// </param>
    /// <param name="sheets">
    /// The sheet host.
    /// </param>
    /// <returns>
    /// The sheet.
    /// </returns>
    public static BottomSheet Timer(NowPlayingViewModel model, SheetHost sheets)
    {
        var items = new StackPanel();
        void Add(string label, SleepChoice choice, string name) => items.Children.Add(Row(label, () =>
        {
            sheets.TryCloseTop();
            model.SetTimer(choice);
        }, name, choice != SleepChoice.Off && choice == model.Session.State.Sleep.Choice));
        Add(ShellTexts.Timer15, SleepChoice.Minutes15, "Timer15");
        Add(ShellTexts.Timer30, SleepChoice.Minutes30, "Timer30");
        Add(ShellTexts.Timer45, SleepChoice.Minutes45, "Timer45");
        Add(ShellTexts.Timer60, SleepChoice.Minutes60, "Timer60");
        Add(model.Session.State.Episode is null ? ShellTexts.TimerEndOfTrack : Strings.Player_TimerEndOfEpisode, SleepChoice.EndOfTrack, "TimerEndOfTrack");
        if (model.IsTimerActive)
        {
            Add(ShellTexts.TimerOff, SleepChoice.Off, "TimerOff");
        }

        return new BottomSheet(Header(ShellTexts.TimerTitle), items) { Kind = SheetKind.Menu };
    }

    /// <summary>
    /// The sheet «Вывод звука» of a computer.
    /// </summary>
    /// <param name="model">
    /// The player.
    /// </param>
    /// <param name="remote">
    /// The choice of the device.
    /// </param>
    /// <param name="devices">
    /// The paired devices.
    /// </param>
    /// <param name="sheets">
    /// The host of the sheet.
    /// </param>
    /// <returns>
    /// The sheet.
    /// </returns>
    internal static BottomSheet Output(NowPlayingViewModel model, Core.Sync.RemotePlayback remote, IReadOnlyList<Core.Sync.SyncDevice> devices, SheetHost sheets)
    {
        BottomSheet? sheet = null;
        void Close()
        {
            // The owner may have closed it and opened another one while the phone was asked.
            if (sheets.Current == sheet)
                sheets.TryCloseTop();
        }

        return sheet = new BottomSheet(Header(ShellTexts.Output), new OutputList(remote, devices, () =>
        {
            Close();
            model.OpenPairing();
        }, Close)) { Kind = SheetKind.Menu };
    }

    /// <summary>
    /// The sheet «О треке», the same for the format button of «Сейчас играет» and for «Подробнее о треке» of a track menu:
    /// «Звук», «Происхождение и проверка» (with the MusicBrainz row), «Кредиты», «В плейлистах», then «Найти копию лучше» and
    /// «Изменить теги». The sections are headings for TalkBack, the sheet scrolls inside, and no line is cut off at a large type.
    /// </summary>
    /// <param name="info">
    /// Its sections.
    /// </param>
    /// <param name="sourceLauncher">
    /// The external source launcher for the platform.
    /// </param>
    /// <param name="actions">
    /// What the sheet can do; without it the sheet only shows.
    /// </param>
    /// <param name="sheets">
    /// The host of the sheet: a touch on a playlist or an artist closes the sheet through it.
    /// </param>
    /// <returns>
    /// The sheet.
    /// </returns>
    public static BottomSheet About(TrackInfo info, Core.Platform.ISourceLinkLauncher? sourceLauncher = null, TrackSheetActions? actions = null, SheetHost? sheets = null)
    {
        var body = new AboutBody(info, sourceLauncher, actions, sheets);
        return new BottomSheet(Header(ShellTexts.AboutTrack), body);
    }

    /// <summary>
    /// The content of the sheet «О треке». It is built again from new facts while the sheet stays open (the analysis of the file
    /// finished, a check was queued), keeping the scroll position and the feedback of the buttons that were pressed.
    /// </summary>
    internal sealed class AboutBody : StackPanel
    {
        private readonly Core.Platform.ISourceLinkLauncher? _sourceLauncher;
        private readonly TrackSheetActions? _actions;
        private readonly SheetHost? _sheets;
        private readonly Dictionary<string, Button> _feedback = [];
        private TrackInfo _info;
        private CreditsSection? _credits;
        private long _creditsTrack;

        /// <summary>
        /// Creates the content.
        /// </summary>
        /// <param name="info">
        /// Its sections.
        /// </param>
        /// <param name="sourceLauncher">
        /// The external source launcher for the platform.
        /// </param>
        /// <param name="actions">
        /// What the sheet can do; without it the sheet only shows.
        /// </param>
        /// <param name="sheets">
        /// The host of the sheet: a touch on a playlist or an artist closes the sheet through it.
        /// </param>
        internal AboutBody(TrackInfo info, Core.Platform.ISourceLinkLauncher? sourceLauncher, TrackSheetActions? actions = null, SheetHost? sheets = null)
        {
            Name = "AboutBody";
            Spacing = 4;
            _sourceLauncher = sourceLauncher;
            _actions = actions;
            _sheets = sheets;
            _info = info;
            Update(info);
        }

        /// <summary>
        /// Shows new facts of the track.
        /// </summary>
        /// <param name="info">
        /// The sections.
        /// </param>
        internal void Update(TrackInfo info)
        {
            _info = info;
            Children.Clear();

            // «Звук»: the format with «Проверить снова» of a failed analysis, the loudness, the file with «Распознать».
            Heading(ShellTexts.SoundSection);
            Part(ShellTexts.FormatSection, info.Format);
            ActionButton(Strings.AnalysisRecheck, info.CheckAgain);
            Sound(info.Sound);
            Part(ShellTexts.LoudnessSection, info.Loudness);
            Part(ShellTexts.FileSection, info.File);
            ActionButton(Strings.AnalysisRecognize, info.Recognize);

            // «Происхождение и проверка»; a Bandcamp source puts its page host on a line of its own.
            Heading(ShellTexts.ProvenanceSection);
            Lines(info.Provenance.Count > 0 ? info.Provenance : [new(ShellTexts.SourceLabel, info.Origin)], info.OriginHost);
            if (info.SourceUri is { } uri)
            {
                var open = Link("OpenTrackSource", DownloadTexts.OpenSource, () => { });
                open.Click += async (_, _) =>
                {
                    if (_sourceLauncher is not null) _sourceLauncher.Open(uri);
                    else if (TopLevel.GetTopLevel(open) is { } top) await top.Launcher.LaunchUriAsync(uri);
                };
                Children.Add(open);
            }

            if (info.MusicBrainz is { } musicBrainz)
            {
                // The MusicBrainz row of metadata enrichment, as it is, under its caption.
                Caption(ShellTexts.MusicBrainzSection);
                Children.Add(new MusicBrainzRow(musicBrainz));
            }

            // «Кредиты». A refresh of the sheet (the analysis of the file finished) keeps the section of the same track as it is: a
            // load that runs keeps its skeletons and its answer, and no second request starts.
            if (info.Credits is { } credits)
            {
                Heading(ShellTexts.CreditsSection);
                if (_credits is not { } kept || _creditsTrack != info.TrackId)
                {
                    kept = new CreditsSection(credits.OpenArtist is null && _actions?.Open is { } openPage
                        ? credits with { OpenArtist = artist => { Close(); openPage(new Shell.ArtistRef(artist)); } }
                        : credits);
                    _credits = kept;
                    _creditsTrack = info.TrackId;
                }

                Children.Add(kept);
            }

            // «В плейлистах»
            if (info.Playlists is { } playlists)
            {
                Heading(ShellTexts.PlaylistsSection);
                Children.Add(Playlists(info, playlists));
            }

            Children.Add(FileActions(info));
        }

        private void Close() => _sheets?.TryCloseTop();

        private void Sound(TrackSoundSection? sound)
        {
            if (sound is null) return;
            Caption(SoundTexts.Section);
            Lines(sound.Measurements);
            if (sound.Text.Length == 0) return;
            var text = Whole(Ui.Text(sound.Text, "Body", 3));
            text.Name = "TrackSound";
            Children.Add(text);
            if (sound.NeedsModel && _actions?.Open is { } open)
            {
                Children.Add(Link("OpenSoundSettings", SoundTexts.Settings, () =>
                {
                    Close();
                    open(new Settings.SettingsSoundRef());
                }));
            }
        }

        private void Heading(string title)
        {
            var heading = Whole(Ui.Text(title, "Headline", 2));
            heading.Name = "AboutSection" + Children.OfType<TextBlock>().Count(t => AutomationProperties.GetHeadingLevel(t) == 2);
            heading.Margin = new Thickness(0, Children.Count == 0 ? 0 : 16, 0, 4);
            AutomationProperties.SetHeadingLevel(heading, 2);
            Children.Add(heading);
        }

        private void Caption(string title)
        {
            // A part of a section: a caption, not a stop of the heading navigation.
            var caption = Whole(Ui.Text(title, "Subhead", 2));
            caption.Margin = new Thickness(0, 8, 0, 0);
            caption.Role(TextBlock.ForegroundProperty, "Text.Secondary");
            Children.Add(caption);
        }

        private void Part(string title, IReadOnlyList<TrackInfoLine> lines)
        {
            if (lines.Count > 0)
            {
                Caption(title);
                Lines(lines);
            }
        }

        private void Lines(IReadOnlyList<TrackInfoLine> lines, string? sourceHost = null)
        {
            foreach (var line in lines)
            {
                var row = new Grid { ColumnDefinitions = new("2*,3*"), ColumnSpacing = 12, MinHeight = 32 };

                // The label stands level with the first line of its value: the same type, both at the top of the row. The text
                // wraps as far as it needs: nothing is cut off at a large type.
                var label = Whole(Ui.Text(line.Label, "Body", 3));
                label.Role(TextBlock.ForegroundProperty, "Text.Secondary");
                label.VerticalAlignment = VerticalAlignment.Top;
                row.Place(label, 0);
                if (sourceHost is not null && line.Label == ShellTexts.SourceLabel)
                {
                    var value = Ui.Paragraph(line.Value.Replace(" · " + sourceHost + " · ", "\n" + sourceHost + "\n", StringComparison.Ordinal));
                    value.Name = "BandcampTrackOrigin";
                    row.RowDefinitions = new RowDefinitions("Auto,Auto");
                    row.Place(value, 0, 1);
                    Grid.SetColumnSpan(value, 2);
                }
                else
                {
                    var value = Whole(Ui.Text(line.Value, "Body", 4));
                    value.VerticalAlignment = VerticalAlignment.Top;
                    row.Place(value, 1);
                }
                AutomationProperties.SetName(row, line.Label + ": " + line.Value);
                Children.Add(row);
            }
        }

        private static Button Link(string name, string label, Action click)
        {
            var button = Ui.Button(label, click);
            button.Name = name;
            button.MinHeight = 48;
            button.HorizontalAlignment = HorizontalAlignment.Left;
            button.Margin = LevelWithText;
            button.Role(Button.ForegroundProperty, "Accent");
            if (button.Content is string)
            {
                // The label keeps the colour of the link, like «Искать снова» above it.
                var text = Whole(Ui.Text(label, "Body", 3));
                text.Role(TextBlock.ForegroundProperty, "Accent");
                button.Content = text;
            }

            AutomationProperties.SetName(button, label);
            return button;
        }

        private StackPanel Playlists(TrackInfo info, IReadOnlyList<Core.Library.TrackPlaylist> playlists)
        {
            var section = new StackPanel { Name = "PlaylistsSection" };
            if (playlists.Count == 0)
            {
                var none = Whole(Ui.Text(ShellTexts.NotInPlaylists, "Body", 2));
                none.Name = "NotInPlaylists";
                none.MinHeight = 32;
                section.Children.Add(none);
                if (_actions?.AddToPlaylist is { } add)
                {
                    section.Children.Add(Link("AboutAddToPlaylist", ShellTexts.ToPlaylist, () => { Close(); add(info.TrackId); }));
                }

                return section;
            }

            AutomationProperties.SetName(section, ShellTexts.PlaylistsSection + ": " + string.Join(", ", playlists.Select(p => p.Name)));
            foreach (var playlist in playlists)
            {
                var target = playlist;
                var link = Link("AboutPlaylist" + target.Id, target.Name, () => { Close(); _actions?.Open?.Invoke(new Shell.PlaylistRef(target.Id)); });
                link.IsEnabled = _actions?.Open is not null;
                section.Children.Add(link);
            }

            return section;
        }

        /// <summary>
        /// The actions on the file. The library health change provides them; until then both entries say they are not available.
        /// </summary>
        private StackPanel FileActions(TrackInfo info)
        {
            var fileActions = new StackPanel { Name = "AboutActions", Margin = new Thickness(0, 16, 0, 0) };
            foreach (var (name, label, run) in new (string, string, Action<ITrackFileActions>)[]
            {
                ("AboutFindBetterCopy", ShellTexts.FindBetterCopy, a => a.FindBetterCopy(info.TrackId)),
                ("AboutEditTags", ShellTexts.EditTags, a => a.EditTags(info.TrackId)),
            })
            {
                var action = Link(name, label, () =>
                {
                    if (_actions?.FileActions is { } provider)
                    {
                        Close();
                        run(provider);
                    }
                });
                action.IsEnabled = _actions?.FileActions is not null && info.TrackId != 0;
                if (!action.IsEnabled)
                {
                    AutomationProperties.SetHelpText(action, ShellTexts.ActionNotAvailable);
                }

                fileActions.Children.Add(action);
            }

            if (_actions?.FileActions is { } marks && info.TrackId != 0)
            {
                SettingsRow mark = null!;
                mark = new SettingsRow(UpgradeTexts.MarkTrack, Strings.SettingsSwitch, () => _ = ToggleMarkAsync(), Strings.SettingsOn, Strings.SettingsOff)
                {
                    Name = "AboutSoulseekMark", IsVisible = false,
                };
                fileActions.Children.Add(mark);
                _ = ShowMarkAsync();

                async Task ShowMarkAsync()
                {
                    if (await marks.ReadMarkAsync(info.TrackId) is { } marked)
                    {
                        mark.IsOn = marked;
                        mark.IsVisible = true;
                    }
                }

                async Task ToggleMarkAsync() => mark.IsOn = await marks.MarkAsync(info.TrackId, !mark.IsOn);
            }

            if (_actions?.FileActions is null)
            {
                var note = Whole(Ui.Text(ShellTexts.ActionNotAvailable, "Caption", 2));
                note.Name = "AboutActionsNote";
                note.Role(TextBlock.ForegroundProperty, "Text.Secondary");
                fileActions.Children.Add(note);
            }

            return fileActions;
        }

        /// <summary>
        /// «Проверить снова» and «Распознать» of the audio analyzer: «В очередь» for three seconds after the press, kept across a
        /// refresh of the sheet.
        /// </summary>
        private void ActionButton(string label, Func<Task>? action)
        {
            if (_feedback.TryGetValue(label, out var previous))
            {
                Children.Add(previous);
                return;
            }

            if (action == null)
            {
                return;
            }

            var button = new Button { Content = label, Margin = LevelWithText };
            button.Classes.Add("text");
            AutomationProperties.SetName(button, label);
            button.Click += async (_, _) =>
            {
                _feedback[label] = button;
                button.IsEnabled = false;
                try
                {
                    await action();
                    button.Content = Strings.AnalysisQueued;
                    AutomationProperties.SetName(button, Strings.AnalysisQueued);
                    Avalonia.Threading.DispatcherTimer.RunOnce(() =>
                    {
                        _feedback.Remove(label);
                        Update(_info);
                    }, TimeSpan.FromSeconds(3));
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    _feedback.Remove(label);
                    button.IsEnabled = true;
                    button.Content = Strings.AnalysisRetry;
                    AutomationProperties.SetName(button, Strings.AnalysisRetry);
                }
            };
            Children.Add(button);
        }
    }

    // A text of the sheet wraps as far as it needs: at a system font of 200 % nothing is trimmed.
    internal static TextBlock Whole(TextBlock text)
    {
        text.TextWrapping = TextWrapping.Wrap;
        text.TextTrimming = TextTrimming.None;
        text.MaxLines = 0;
        return text;
    }

    /// <summary>
    /// The queue sheet with its pinned total, «Очистить» and «Сохранить как плейлист».
    /// </summary>
    /// <param name="queue">
    /// The queue.
    /// </param>
    /// <param name="sheets">
    /// The sheet host.
    /// </param>
    /// <param name="view">
    /// The list.
    /// </param>
    /// <param name="dialogs">
    /// Where the sheets of its buttons open, when the queue is a column of the page.
    /// </param>
    /// <returns>
    /// The sheet.
    /// </returns>
    public static BottomSheet Queue(QueueSheetViewModel queue, SheetHost sheets, QueueSheetView view, SheetHost? dialogs = null)
    {
        var total = Ui.Text(queue.TotalText, "Subhead");
        total.Name = "QueueTotal";
        var clear = Ui.Button(ShellTexts.Clear, queue.Clear);
        clear.Name = "QueueClear";
        clear.Classes.Add("link");
        clear.HorizontalAlignment = HorizontalAlignment.Right;
        clear.HorizontalContentAlignment = HorizontalAlignment.Right;
        var save = Ui.Button(ShellTexts.SaveAsPlaylist, () => ShowSave(queue, dialogs ?? sheets), "link");
        save.Name = "QueueSave";
        AutomationProperties.SetName(clear, ShellTexts.Clear);
        AutomationProperties.SetName(save, ShellTexts.SaveAsPlaylist);
        clear.Role(Button.ForegroundProperty, "Accent");
        save.Role(Button.ForegroundProperty, "Accent");

        total.TextWrapping = TextWrapping.Wrap;
        total.TextTrimming = TextTrimming.None;
        total.MaxLines = 0;
        var actions = new Grid { ColumnDefinitions = new("*,Auto"), ColumnSpacing = 12 };
        actions.Place(save, 0);
        actions.Place(clear, 1);
        var footer = new StackPanel { Children = { new Sync.QueueArrivalBar(Ui.Service<Core.Sync.DeviceLink>()), total, actions } };
        void Update()
        {
            total.Text = queue.TotalText;
            clear.IsVisible = queue.CanClear;
            save.IsVisible = queue.CanSave;
        }

        void OnChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e) => Update();
        var sheet = new BottomSheet(Header(ShellTexts.Queue), view, footer) { Kind = SheetKind.Panel };
        view.Sheet = sheet;

        // The queue outlives the sheet, which can also go together with its page, without being closed.
        sheet.AttachedToVisualTree += (_, _) =>
        {
            queue.PropertyChanged += OnChanged;
            Update();
        };
        sheet.DetachedFromVisualTree += (_, _) => queue.PropertyChanged -= OnChanged;
        Update();
        return sheet;
    }

    /// <summary>
    /// Opens «Сохранить как плейлист»: the field and the pinned «Сохранить», unavailable while the name is empty.
    /// </summary>
    /// <param name="queue">
    /// The queue.
    /// </param>
    /// <param name="sheets">
    /// The sheet host.
    /// </param>
    public static void ShowSave(QueueSheetViewModel queue, SheetHost sheets)
    {
        if (queue.Save is not { } model)
        {
            return;
        }

        model.Reset();
        var field = new TextBox { Name = "PlaylistNameBox", PlaceholderText = ShellTexts.PlaylistName, MaxLength = 200 };
        var save = new Button { Name = "PlaylistSaveButton", Content = ShellTexts.Save, HorizontalAlignment = HorizontalAlignment.Stretch, IsEnabled = false };
        save.Classes.Add("primary");
        AutomationProperties.SetName(save, ShellTexts.Save);
        var hint = field.RequiredName(save, ShellTexts.EnterName);
        hint.Name = "PlaylistNameHint";
        field.TextChanging += (_, _) =>
        {
            model.Name = field.Text ?? string.Empty;
            save.IsEnabled = model.CanSave;
        };
        save.Click += (_, _) => _ = model.SaveAsync();
        void OnClosed() => sheets.TryCloseTop();
        model.Closed += OnClosed;
        var sheet = new BottomSheet(Header(ShellTexts.NewPlaylistTitle), new StackPanel { Spacing = 8, Children = { field, hint } }, save);
        void OnSheetClosed(BottomSheet closed)
        {
            if (ReferenceEquals(closed, sheet))
            {
                model.Closed -= OnClosed;
                sheets.Closed -= OnSheetClosed;
            }
        }

        sheets.Closed += OnSheetClosed;
        sheets.Show(sheet);
        field.Focus();
    }
}
