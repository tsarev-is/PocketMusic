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
    /// <returns>
    /// The row.
    /// </returns>
    public static Button Row(string label, Action click, string? name = null)
    {
        var row = Ui.Button(label, click);
        row.Name = name;
        row.MinHeight = 56;
        row.HorizontalAlignment = HorizontalAlignment.Stretch;
        row.HorizontalContentAlignment = HorizontalAlignment.Left;
        row.Margin = new Thickness(-12, 0);
        AutomationProperties.SetName(row, label);
        return row;
    }

    /// <summary>
    /// The sleep timer: «15 мин» … «До конца трека», and «Выключить таймер» while it runs.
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
        }, name));
        Add(ShellTexts.Timer15, SleepChoice.Minutes15, "Timer15");
        Add(ShellTexts.Timer30, SleepChoice.Minutes30, "Timer30");
        Add(ShellTexts.Timer45, SleepChoice.Minutes45, "Timer45");
        Add(ShellTexts.Timer60, SleepChoice.Minutes60, "Timer60");
        Add(ShellTexts.TimerEndOfTrack, SleepChoice.EndOfTrack, "TimerEndOfTrack");
        if (model.IsTimerActive)
        {
            Add(ShellTexts.TimerOff, SleepChoice.Off, "TimerOff");
        }

        return new BottomSheet(Header(ShellTexts.TimerTitle), items);
    }

    /// <summary>
    /// The sheet «О треке».
    /// </summary>
    /// <param name="info">
    /// Its sections.
    /// </param>
    /// <returns>
    /// The sheet.
    /// </returns>
    /// <param name="sourceLauncher">
    /// The external source launcher for the platform.
    /// </param>
    public static BottomSheet About(TrackInfo info, Core.Platform.ISourceLinkLauncher? sourceLauncher = null)
    {
        var body = new AboutBody(info, sourceLauncher);
        var sheet = new BottomSheet(Header(ShellTexts.AboutTrack), body);
        ScrollIndicator.ShowWhileScrolling(sheet.Body);
        return sheet;
    }

    internal sealed class AboutBody : StackPanel
    {
        private TrackInfo _info;
        private readonly Core.Platform.ISourceLinkLauncher? _sourceLauncher;
        private readonly Dictionary<string, Button> _feedback = [];

        internal AboutBody(TrackInfo info, Core.Platform.ISourceLinkLauncher? sourceLauncher)
        {
            Name = "AboutBody";
            Spacing = 4;
            _sourceLauncher = sourceLauncher;
            _info = info;
            Update(info);
        }

        internal void Update(TrackInfo info)
        {
            _info = info;
            Children.Clear();
            Section(ShellTexts.FileSection, info.File);
            ActionButton(Strings.AnalysisRecognize, info.Recognize);
            Section(ShellTexts.FormatSection, info.Format);
            ActionButton(Strings.AnalysisRecheck, info.CheckAgain);
            Section(ShellTexts.LoudnessSection, info.Loudness);
            Section(DownloadTexts.OriginHeading, [new(DownloadTexts.Source, info.Origin)], info.OriginHost);
            if (info.SourceUri is { } uri)
            {
                var open = new Button { Content = DownloadTexts.OpenSource, Name = "OpenTrackSource" };
                open.Click += async (_, _) =>
                {
                    if (_sourceLauncher is not null) _sourceLauncher.Open(uri);
                    else if (TopLevel.GetTopLevel(open) is { } top) await top.Launcher.LaunchUriAsync(uri);
                };
                Children.Add(open);
            }

            if (info.MusicBrainz is { } musicBrainz)
            {
                var heading = Ui.Text(ShellTexts.MusicBrainzSection, "Headline");
                heading.Margin = new Thickness(0, 12, 0, 4);
                AutomationProperties.SetHeadingLevel(heading, 2);
                Children.Add(heading);
                Children.Add(new MusicBrainzRow(musicBrainz));
            }

        }

        private void Section(string title, IReadOnlyList<TrackInfoLine> lines, string? sourceHost = null)
        {
            if (lines.Count == 0)
            {
                return;
            }

            var heading = Ui.Text(title, "Headline");
            heading.Margin = new Thickness(0, 12, 0, 4);
            AutomationProperties.SetHeadingLevel(heading, 2);
            Children.Add(heading);
            foreach (var line in lines)
            {
                var row = new Grid { ColumnDefinitions = new("2*,3*"), ColumnSpacing = 12, MinHeight = 32 };
                // The label stands level with the first line of its value: the same type, both at the top of the row.
                var label = Ui.Text(line.Label, "Body", 3);
                label.Role(TextBlock.ForegroundProperty, "Text.Secondary");
                label.VerticalAlignment = VerticalAlignment.Top;
                row.Place(label, 0);
                if (sourceHost is not null)
                {
                    var value = Ui.Paragraph(line.Value.Replace(" · " + sourceHost + " · ", "\n" + sourceHost + "\n", StringComparison.Ordinal));
                    value.Name = "BandcampTrackOrigin";
                    row.RowDefinitions = new RowDefinitions("Auto,Auto");
                    row.Place(value, 0, 1);
                    Grid.SetColumnSpan(value, 2);
                }
                else
                {
                    var value = Ui.Text(line.Value, "Body", 4);
                    value.VerticalAlignment = VerticalAlignment.Top;
                    row.Place(value, 1);
                }
                AutomationProperties.SetName(row, line.Label + ": " + line.Value);
                Children.Add(row);
            }
        }

        private void ActionButton(string label, Func<Task>? action)
        {
            if (_feedback.TryGetValue(label, out var previous))
            {
                Children.Add(previous);
                return;
            }
            if (action == null) return;
            var button = new Button { Content = label };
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
    /// <returns>
    /// The sheet.
    /// </returns>
    public static BottomSheet Queue(QueueSheetViewModel queue, SheetHost sheets, QueueSheetView view)
    {
        var total = Ui.Text(queue.TotalText, "Subhead");
        total.Name = "QueueTotal";
        var clear = Ui.Button(ShellTexts.Clear, queue.Clear);
        clear.Name = "QueueClear";
        var save = Ui.Button(ShellTexts.SaveAsPlaylist, () => ShowSave(queue, sheets));
        save.Name = "QueueSave";
        AutomationProperties.SetName(clear, ShellTexts.Clear);
        AutomationProperties.SetName(save, ShellTexts.SaveAsPlaylist);
        // Give the total the full content width above the action buttons.
        foreach (var action in new[] { save, clear })
        {
            action.Classes.Add("text");
            action.Role(Button.ForegroundProperty, "Accent");
            action.MinHeight = 48;
            action.Padding = new Thickness(12, 0);
        }

        total.TextWrapping = TextWrapping.Wrap;
        total.TextTrimming = TextTrimming.None;
        total.MaxLines = 0;
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Children = { save, clear } };
        actions.Margin = new Thickness(0, 0, -12, 0);
        var footer = new StackPanel { Children = { total, actions } };
        void Update()
        {
            total.Text = queue.TotalText;
            clear.IsVisible = queue.CanClear;
            save.IsVisible = queue.CanSave;
        }

        void OnChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e) => Update();
        queue.PropertyChanged += OnChanged;
        Update();
        var sheet = new BottomSheet(Header(ShellTexts.Queue), view, footer);
        view.Sheet = sheet;
        void OnClosed(BottomSheet closed)
        {
            if (ReferenceEquals(closed, sheet))
            {
                queue.PropertyChanged -= OnChanged;
                sheets.Closed -= OnClosed;
            }
        }

        sheets.Closed += OnClosed;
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
        AutomationProperties.SetName(field, ShellTexts.PlaylistName);
        var hint = Ui.Text(ShellTexts.EnterName, "Caption");
        hint.Name = "PlaylistNameHint";
        hint.Role(TextBlock.ForegroundProperty, "Text.Secondary");
        var save = new Button { Name = "PlaylistSaveButton", Content = ShellTexts.Save, HorizontalAlignment = HorizontalAlignment.Stretch, IsEnabled = false };
        save.Classes.Add("primary");
        AutomationProperties.SetName(save, ShellTexts.Save);
        AutomationProperties.SetHelpText(save, ShellTexts.EnterName);
        field.TextChanged += (_, _) =>
        {
            model.Name = field.Text ?? string.Empty;
            save.IsEnabled = model.CanSave;
            hint.IsVisible = !model.CanSave;
            AutomationProperties.SetHelpText(save, model.Hint);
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
