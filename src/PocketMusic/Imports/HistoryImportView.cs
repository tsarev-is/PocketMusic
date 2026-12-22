using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PocketMusic.Core.Sources.Imports;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Resources;
using PocketMusic.Shell;
using PocketMusic.Texts;
using PocketMusic.ViewModels;

namespace PocketMusic.Imports;

/// <summary>
/// The import screen. Each state is a named block the headless tests can read.
/// </summary>
public sealed class HistoryImportView : UserControl
{
    private readonly HistoryImportViewModel _model;
    private readonly Control? _transfer;
    private readonly StackPanel _root = new() { Spacing = 12, Margin = new Avalonia.Thickness(16) };
    private readonly TextBlock _supported;
    private readonly TextBlock _howTo;
    private readonly TextBlock _progress;
    private readonly TextBlock _message;
    private readonly TextBlock _summary;
    private readonly TextBlock _unrecognized;
    private readonly TextBlock _html;
    private readonly TextBlock _sample;
    private readonly TextBlock _searchNote;
    private readonly ItemsControl _reviews;
    private readonly ItemsControl _past;
    private readonly TextBlock _deleteQuestion;
    private readonly StackPanel _columnChoice = new() { Spacing = 8 };
    private readonly StackPanel _writing = new() { Spacing = 12 };
    private readonly ComboBox _artistColumn;
    private readonly ComboBox _titleColumn;
    private readonly StackPanel _confirm = new() { Spacing = 8 };
    private readonly ToggleSwitch _hearts;
    private readonly ToggleSwitch _wishlist;
    private readonly Button _import;
    private readonly Button _pick;
    private readonly Button _cancelParse;
    private readonly Button _cancel;
    private readonly Button _columns;
    private readonly Button _findButton;
    private readonly Button _interrupted;

    /// <summary>
    /// Creates the view.
    /// </summary>
    /// <param name="model">
    /// The screen.
    /// </param>
    public HistoryImportView(HistoryImportViewModel model, Action? openTransfer = null)
    {
        _model = model;
        DataContext = model;
        _supported = Text("SupportedFormats", HistoryImportTexts.Supported);
        _howTo = Text("ExportInstructions", HistoryImportTexts.HowTo);
        _progress = Text("ParseProgress", "");
        _message = Text("ImportError", "");
        _summary = Text("ImportSummary", "");
        _unrecognized = Text("UnrecognizedLines", "");
        _html = Text("HtmlNotice", HistoryImportTexts.HtmlHistory);
        _sample = Text("ColumnSample", "");
        _searchNote = Text("SearchNote", "");
        _artistColumn = new ComboBox { Name = "ArtistColumn", HorizontalAlignment = HorizontalAlignment.Stretch };
        _titleColumn = new ComboBox { Name = "TitleColumn", HorizontalAlignment = HorizontalAlignment.Stretch };
        var columnsTitle = Text("ColumnsTitle", HistoryImportTexts.ColumnsTitle);
        columnsTitle.Classes.Add("TextHeadline");
        AutomationProperties.SetHeadingLevel(columnsTitle, 2);
        _columnChoice.Children.AddRange([
            columnsTitle, _sample, Text(null, Strings.LibSortArtist), _artistColumn, Text(null, Strings.LibSortName), _titleColumn,
        ]);
        AutomationProperties.SetName(_artistColumn, Strings.LibSortArtist);
        AutomationProperties.SetName(_titleColumn, Strings.LibSortName);
        _writing.Children.AddRange([Text("ImportWriting", HistoryImportTexts.Applying), new ProgressBar { IsIndeterminate = true }]);
        _artistColumn.SelectionChanged += (_, _) =>
        {
            if (_artistColumn.SelectedIndex >= 0)
            {
                model.ArtistColumn = _artistColumn.SelectedIndex;
            }
        };
        _titleColumn.SelectionChanged += (_, _) =>
        {
            if (_titleColumn.SelectedIndex >= 0)
            {
                model.TitleColumn = _titleColumn.SelectedIndex;
            }
        };
        _reviews = new ItemsControl
        {
            Name = "ReviewList",
            ItemsPanel = new FuncTemplate<Panel?>(() => new StackPanel { Spacing = 12 }),
            ItemTemplate = new FuncDataTemplate<HistoryReviewRow>((row, _) =>
            {
                var accept = Action("ThisOne", HistoryImportTexts.ThisOne, () => model.Answer(row.Key, true), "text");
                var reject = Action("NotThis", HistoryImportTexts.NotThis, () => model.Answer(row.Key, false), "text");
                accept.HorizontalAlignment = HorizontalAlignment.Left;
                reject.HorizontalAlignment = HorizontalAlignment.Left;
                var panel = new StackPanel
                {
                    Spacing = 4,
                    Children =
                    {
                        Text("ReviewExport", HistoryImportTexts.InExport(row.ExportLabel)),
                        Text("ReviewCandidate", HistoryImportTexts.InCollection(row.Candidate, row.Album, row.DurationMs)),
                        new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { accept, reject } },
                    },
                };
                AutomationProperties.SetName(panel, row.AccessibleName);
                return panel;
            }),
        };
        _past = new ItemsControl
        {
            Name = "PastImports",
            ItemsPanel = new FuncTemplate<Panel?>(() => new StackPanel { Spacing = 8 }),
            ItemTemplate = new FuncDataTemplate<PastImport>((import, _) =>
            {
                var id = import.Id;
                var remove = Action("DeleteImport", HistoryImportTexts.Delete, () => model.AskDelete(id), "text");
                remove.Tag = id;
                remove.HorizontalAlignment = HorizontalAlignment.Left;
                var line = HistoryImportTexts.PastSummary(import);
                var panel = new StackPanel
                {
                    Spacing = 4,
                    Children = { Text("PastImport", line), remove },
                };
                AutomationProperties.SetName(panel, line);
                return panel;
            }),
        };
        _hearts = Switch("HeartsSwitch");
        _wishlist = Switch("WishlistSwitch");
        _hearts.IsCheckedChanged += (_, _) => model.Hearts = _hearts.IsChecked == true;
        _wishlist.IsCheckedChanged += (_, _) => model.ToWishlist = _wishlist.IsChecked == true;
        _pick = Action("PickFile", HistoryImportTexts.PickFile, () => _ = model.PickAsync());
        _cancelParse = Action("CancelParse", HistoryImportTexts.CancelParse, () => model.CancelParse());
        _cancel = Action("CancelImport", HistoryImportTexts.Cancel, () => model.CancelPreview());
        _import = Action("Import", HistoryImportTexts.Import, () => _ = model.ImportAsync(), "primary");
        _columns = Action("ApplyColumns", HistoryImportTexts.ColumnsApply, () => _ = model.ApplyColumnsAsync());
        _findButton = new Button
        {
            Name = "FindMissing", HorizontalAlignment = HorizontalAlignment.Stretch, Command = model.FindMissingCommand,
        };
        _findButton.Classes.Add("secondary");
        _interrupted = Action("InterruptedBanner", HistoryImportTexts.Interrupted, () => _ = model.DismissInterruptedAsync());
        var confirm = Action("ConfirmDelete", HistoryImportTexts.DeleteConfirm, () => _ = model.ConfirmDeleteAsync());
        var keep = Action("CancelDelete", HistoryImportTexts.Cancel, () => model.ConfirmingDelete = false);
        _deleteQuestion = Text("DeleteQuestion", HistoryImportTexts.DeleteQuestion);
        _confirm.Children.Add(_deleteQuestion);
        _confirm.Children.Add(confirm);
        _confirm.Children.Add(keep);
        _root.Children.AddRange([
            _interrupted, _supported, _howTo, _pick, _past, _progress, _cancelParse, _writing, _message, _html,
            _columnChoice, _columns,
            _summary, _unrecognized, SwitchRow(HistoryImportTexts.Hearts, _hearts), SwitchRow(HistoryImportTexts.ToWishlist, _wishlist),
            _reviews, _import, _cancel, _findButton, _searchNote, _confirm,
        ]);
        if (openTransfer is not null)
        {
            _transfer = new SettingsRow(AccountTransferTexts.Transfer, Strings.SettingsOpen, openTransfer);
            _root.Children.Insert(0, _transfer);
        }
        var scroll = new ScrollViewer { Content = _root };
        Content = Page(HistoryImportTexts.SettingsEntry, scroll);
        model.PropertyChanged += (_, change) => UiThread.Run(() => Show(change.PropertyName));
        Show(null);
    }

    private void Show(string? property)
    {
        var phase = _model.Phase;
        _interrupted.IsVisible = _model.ShowInterrupted;
        if (_transfer is not null) _transfer.IsVisible = phase == HistoryImportPhase.Intro || phase == HistoryImportPhase.Error && _model.IsVkArchive;
        _supported.IsVisible = phase == HistoryImportPhase.Intro;
        _howTo.IsVisible = phase == HistoryImportPhase.Intro;
        _pick.IsVisible = phase is HistoryImportPhase.Intro or HistoryImportPhase.Error;
        _past.IsVisible = phase == HistoryImportPhase.Intro;
        _progress.IsVisible = phase == HistoryImportPhase.Parsing;
        _progress.Text = _model.ProgressText;
        _cancelParse.IsVisible = phase == HistoryImportPhase.Parsing;
        _message.IsVisible = phase is HistoryImportPhase.Error || (_model.Message.Length > 0 && phase == HistoryImportPhase.Intro);
        _message.Text = _model.Message;
        _html.IsVisible = _model.ShowHtmlNotice && phase == HistoryImportPhase.Preview;
        _sample.Text = _model.Sample;
        var columns = phase == HistoryImportPhase.Columns;
        _columnChoice.IsVisible = columns;
        _writing.IsVisible = phase == HistoryImportPhase.Applying;
        if (columns && !ReferenceEquals(_artistColumn.Tag, _model.Headers))
        {
            _artistColumn.Tag = _model.Headers;
            FillColumns(_artistColumn, _model.ArtistColumn);
            FillColumns(_titleColumn, _model.TitleColumn);
        }

        _columns.IsVisible = columns;
        _summary.IsVisible = phase is HistoryImportPhase.Preview or HistoryImportPhase.Result;
        _summary.Text = _model.Summary;
        _unrecognized.IsVisible = phase == HistoryImportPhase.Preview && _model.Unrecognized.Length > 0;
        _unrecognized.Text = _model.Unrecognized;
        var preview = phase == HistoryImportPhase.Preview && _model.CanImport;
        if (_hearts.Parent is Control heartsRow)
        {
            heartsRow.IsVisible = preview;
        }

        if (_wishlist.Parent is Control wishlistRow)
        {
            wishlistRow.IsVisible = preview;
        }
        _reviews.IsVisible = phase == HistoryImportPhase.Preview && _model.Reviews.Count > 0;
        _import.IsVisible = _model.CanImport;
        _cancel.IsVisible = phase is HistoryImportPhase.Preview or HistoryImportPhase.Columns;
        _findButton.IsVisible = phase == HistoryImportPhase.Result && _model.FindLabel.Length > 0;
        _findButton.Content = _model.FindLabel;
        _searchNote.IsVisible = phase == HistoryImportPhase.Result && _model.SearchNote.Length > 0;
        _searchNote.Text = _model.SearchNote;
        _confirm.IsVisible = _model.ConfirmingDelete;
        _deleteQuestion.Text = _model.DeleteDetail;
        if (property == nameof(HistoryImportViewModel.ConfirmingDelete) && _model.ConfirmingDelete)
        {
            // The question stands under everything else, often below the edge of the screen.
            Dispatcher.UIThread.Post(() => _confirm.BringIntoView(), DispatcherPriority.Loaded);
        }

        if (property is null or nameof(HistoryImportViewModel.Reviews))
        {
            if (!ReferenceEquals(_reviews.ItemsSource, _model.Reviews))
            {
                _reviews.ItemsSource = _model.Reviews;
            }
        }

        if (property is null or nameof(HistoryImportViewModel.Past))
        {
            if (!ReferenceEquals(_past.ItemsSource, _model.Past))
            {
                _past.ItemsSource = _model.Past;
            }
        }
    }

    private void FillColumns(ComboBox box, int selected)
    {
        box.Items.Clear();
        foreach (var header in _model.Headers)
        {
            box.Items.Add(header);
        }

        box.SelectedIndex = _model.Headers.Count == 0 ? -1 : Math.Clamp(selected, 0, _model.Headers.Count - 1);
    }

    private static TextBlock Text(string? name, string value)
    {
        return new TextBlock { Name = name, Text = value, TextWrapping = Avalonia.Media.TextWrapping.Wrap };
    }

    private static Control Page(string title, Control content)
    {
        var back = new Button { Classes = { "icon" }, Name = "ImportBack", Content = new PmIcon { Text = Icons.ArrowBack } };
        AutomationProperties.SetName(back, Strings.SettingsBack);
        back.Click += (_, _) => back.FindAncestorOfType<ShellView>()?.HandleBack();
        var header = new RootHeader(title, "ImportPageTitle", back: back);
        DockPanel.SetDock(header, Dock.Top);
        return new DockPanel { Children = { header, content } };
    }

    private static ToggleSwitch Switch(string name)
    {
        return new ToggleSwitch
        {
            Name = name,
            IsChecked = true,
            OnContent = Strings.HistoryImport_On,
            OffContent = Strings.HistoryImport_Off,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
        };
    }

    private static Control SwitchRow(string label, ToggleSwitch toggle)
    {
        var caption = Ui.Text(label, lines: 2);
        var row = new ItemRow(label, () => toggle.IsChecked = toggle.IsChecked != true, caption, toggle);
        row.Surface.Focusable = false;
        AutomationProperties.SetAccessibilityView(row.Surface, AccessibilityView.Raw);
        AutomationProperties.SetName(toggle, label);
        return row;
    }

    private static Button Action(string name, string label, Action click, string style = "secondary")
    {
        var button = Ui.Button(label, click, style);
        button.Name = name;
        if (style != "text")
        {
            button.HorizontalAlignment = HorizontalAlignment.Stretch;
        }

        return button;
    }
}
