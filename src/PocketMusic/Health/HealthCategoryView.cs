using Avalonia;
using Avalonia.Automation;
using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.VisualTree;
using PocketMusic.Core.Library.Health;
using PocketMusic.Core.Text;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Settings;
using PocketMusic.Texts;

namespace PocketMusic.Health;

/// <summary>
/// The list of one category: a row per track, album, file or group, with its own focus and a separate ⋮ that opens the actions.
/// </summary>
public sealed class HealthCategoryView : UserControl
{
    private readonly HealthCategoryViewModel _model;
    private readonly AvaloniaList<object> _rows = [];

    private enum Header
    {
        Empty,
        FindCovers,
        CoversDisabled,
        FindLyrics,
        FixTags,
    }

    /// <summary>
    /// «Не проверено: N» of «Нет текста» with no row yet.
    /// </summary>
    private sealed record UncheckedRow(int Count);

    /// <summary>
    /// «Исправляем теги: N из M» in place of the button while the files are written.
    /// </summary>
    private sealed record TagsFixRow(int Done, int Total);

    /// <summary>
    /// Creates the list.
    /// </summary>
    /// <param name="model">
    /// The category.
    /// </param>
    public HealthCategoryView(HealthCategoryViewModel model)
    {
        _model = model;
        Name = "HealthCategory";
        var list = new ItemsControl
        {
            ItemsSource = _rows,
            ItemsPanel = new FuncTemplate<Panel?>(() => new VirtualizingStackPanel()),
            ItemTemplate = new FuncDataTemplate<object>((row, _) => MakeRow(row), supportsRecycling: false),
        };
        Content = SettingsLayout.PageWithList(HealthTexts.Name(model.Category), new ScrollViewer { Content = list, Margin = new Thickness(16, 8, 16, 0) });
        Update();
        AttachedToVisualTree += (_, _) =>
        {
            // What the model holds now, also what changed while the list was covered and not listening.
            Update();
            _model.PropertyChanged += ModelChanged;
            _model.StartObserving();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            _model.PropertyChanged -= ModelChanged;
            _model.StopObserving();
        };
    }

    private void ModelChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e) => Update();

    private void Update()
    {
        if (!_model.Loaded)
        {
            return;
        }

        var next = new List<object>();
        if (_model.Batch is { } progress)
        {
            // The progress itself is the row: a new step is a new row, the same step keeps it.
            next.Add(progress);
        }
        else if (_model.Category == HealthCategory.NoCover && _model.Items.Count > 0)
        {
            next.Add(_model.CoversEnabled ? Header.FindCovers : Header.CoversDisabled);
        }
        else if (_model.Category == HealthCategory.NoLyrics)
        {
            next.Add(Header.FindLyrics);
        }
        else if (_model.Category == HealthCategory.LegacyTags && _model.TagsFix is { } fix)
        {
            next.Add(new TagsFixRow(fix.Done, fix.Total));
        }
        else if (_model.Category == HealthCategory.LegacyTags && _model.Items.Count > 0)
        {
            next.Add(Header.FixTags);
        }

        next.AddRange(_model.Items);
        next.AddRange(_model.Groups);
        if (_model.Items.Count == 0 && _model.Groups.Count == 0)
        {
            next.Add(_model.Category == HealthCategory.NoLyrics && _model.UncheckedLyrics > 0 ? new UncheckedRow(_model.UncheckedLyrics) : Header.Empty);
        }

        Apply(_rows, next);
    }

    /// <summary>
    /// Brings the rows to the new list by their stable identity: the unchanged rows at the start and at the end stay the same controls (and
    /// keep the focus of TalkBack), only the changed middle is replaced.
    /// </summary>
    /// <param name="rows">
    /// The rows on screen.
    /// </param>
    /// <param name="next">
    /// The rows to show.
    /// </param>
    internal static void Apply(AvaloniaList<object> rows, IReadOnlyList<object> next)
    {
        var prefix = 0;
        while (prefix < rows.Count && prefix < next.Count && Same(rows[prefix], next[prefix]))
        {
            prefix++;
        }

        var suffix = 0;
        while (suffix < rows.Count - prefix && suffix < next.Count - prefix && Same(rows[rows.Count - 1 - suffix], next[next.Count - 1 - suffix]))
        {
            suffix++;
        }

        var removed = rows.Count - prefix - suffix;
        if (removed > 0)
        {
            rows.RemoveRange(prefix, removed);
        }

        var added = next.Count - prefix - suffix;
        if (added > 0)
        {
            rows.InsertRange(prefix, next.Skip(prefix).Take(added));
        }
    }

    // A row is the same while what it shows is the same: a record compares its values, a group the versions of its copies.
    private static bool Same(object a, object b) => (a, b) switch
    {
        (DuplicateGroup x, DuplicateGroup y) => GroupKey(x) == GroupKey(y)
            && x.Copies.Select(c => (c.Title, c.Artist, c.Album, c.BitrateKbps)).SequenceEqual(y.Copies.Select(c => (c.Title, c.Artist, c.Album, c.BitrateKbps))),
        _ => Equals(a, b),
    };

    private static string GroupKey(DuplicateGroup group) =>
        string.Join(',', group.Copies.Select(copy => $"{copy.TrackId}:{copy.FileId}:{copy.Sha256}"));

    private Control MakeRow(object? row) => row switch
    {
        HealthItem item => ItemRow(item),
        DuplicateGroup group => GroupRow(group),
        Header.FindCovers => SettingsLayout.Button(HealthTexts.FindCovers, () => _ = _model.FindCoversAsync(), "secondary"),
        Header.CoversDisabled => CoversDisabled(),
        Header.FindLyrics => SettingsLayout.Button(HealthTexts.FindLyrics, () => _ = _model.FindLyricsAsync(), "secondary"),
        Header.FixTags => SettingsLayout.Button(HealthTexts.FixTags, () => _ = _model.FixTagsAsync(), "secondary"),
        HealthBatchProgress progress => Progress(progress),
        TagsFixRow fix => ProgressLine(HealthTexts.TagsFixing(fix.Done, fix.Total)),
        UncheckedRow waiting => new EmptyState(Icons.Lyrics, HealthTexts.Unchecked(waiting.Count), HealthTexts.LyricsUnchecked),
        _ => new EmptyState(Icons.CheckCircle, HealthTexts.Ok, HealthTexts.CategoryClean),
    };

    private Control CoversDisabled()
    {
        var row = new SettingsRow(HealthTexts.CoversDisabled) { Name = "HealthCoversDisabled" };
        row.SetAction(SettingsLayout.TextAction(HealthTexts.Enable, _model.EnableCovers));
        return row;
    }

    private static Control Progress(HealthBatchProgress batch)
    {
        var text = batch.WaitingNetwork ? HealthTexts.WaitingNetwork : HealthTexts.BatchProgress(batch.Kind, batch.Done, batch.Total);
        return ProgressLine(text);
    }

    private static Control ProgressLine(string text)
    {
        var label = SettingsLayout.Text(text, "Subhead");
        label.Name = "HealthBatchProgress";
        AutomationProperties.SetName(label, text);
        return label;
    }

    private SettingsRow ItemRow(HealthItem item)
    {
        var row = new SettingsRow(item.Title, activate: () => Activate(item)) { Description = Describe(item) };
        row.SetAction(Ui.IconButton(Icons.MoreVert, $"{HealthTexts.More}, {item.Title}", () => OpenMenu(item)));
        return row;
    }

    private SettingsRow GroupRow(DuplicateGroup group)
    {
        var first = group.Copies[0];
        var row = new SettingsRow(first.Title, activate: () => OpenGroup(group))
        {
            Description = $"{first.Artist} · {RuPlural.Copy.Count(group.Copies.Count)}",
        };
        return row;
    }

    /// <summary>
    /// The folder of a file without a track as the owner knows it: from <c>Music/PocketMusic</c>, not from the root of the storage.
    /// </summary>
    /// <param name="path">
    /// The absolute path of the file.
    /// </param>
    /// <returns>
    /// The folder from <c>Music/PocketMusic</c>, or the whole folder when the file lies elsewhere.
    /// </returns>
    internal static string Folder(string path) => InCollection(Path.GetDirectoryName(path) ?? path);

    /// <summary>
    /// A path as the owner knows it: from <c>Music/PocketMusic</c>, not from the root of the storage.
    /// </summary>
    /// <param name="path">
    /// The absolute path of a file or a folder.
    /// </param>
    /// <returns>
    /// The path from <c>Music/PocketMusic</c>, or the whole path when it lies elsewhere.
    /// </returns>
    internal static string InCollection(string path)
    {
        const string collection = "/Music/PocketMusic";
        var start = path.IndexOf(collection + "/", StringComparison.Ordinal);
        if (start < 0 && path.EndsWith(collection, StringComparison.Ordinal))
        {
            start = path.Length - collection.Length;
        }

        return start < 0 ? path : SettingsText.CollectionFolder + path[(start + collection.Length)..];
    }

    private static string Describe(HealthItem item)
    {
        var parts = new List<string?>();
        switch (item.Category)
        {
            case HealthCategory.Unsupported:
                parts.Add(item.Path is { } path ? Folder(path) : null);
                parts.Add(item.Format);
                parts.Add(item.Size is { } size ? SettingsText.Size(size) : null);
                break;
            case HealthCategory.Upscale:
                parts.Add(item.Subtitle);
                parts.Add(item.CutoffHz is { } cutoff ? HealthTexts.Cutoff(cutoff) : null);
                break;
            case HealthCategory.BelowTarget:
                parts.Add(item.Subtitle);
                parts.Add(HealthTexts.Reason(item));
                break;
            case HealthCategory.Broken:
                parts.Add(item.TrackId is null && item.Path is { } unreadable ? Folder(unreadable) : item.Subtitle);
                parts.Add(item.Note == HealthNote.Rechecking ? null : HealthTexts.NotDecodable);
                break;
            default:
                parts.Add(item.Subtitle);
                break;
        }

        parts.Add(item.Note switch
        {
            HealthNote.NeedsReview => HealthTexts.NeedsReview,
            HealthNote.Recognizing => HealthTexts.Recognizing,
            HealthNote.NotRecognized => HealthTexts.NotRecognized,
            HealthNote.ServiceUnavailable => HealthTexts.ServiceUnavailable,
            HealthNote.NotInLrclib => HealthTexts.NotInLrclib,
            HealthNote.WaitingNetwork => HealthTexts.WaitingNetwork,
            HealthNote.Rechecking => HealthTexts.Rechecking,
            _ => null,
        });
        return string.Join(" · ", parts.Where(part => !string.IsNullOrEmpty(part)));
    }

    private void Activate(HealthItem item)
    {
        if (item.Note == HealthNote.NeedsReview)
        {
            _model.OpenDetails(item);
            return;
        }

        OpenMenu(item);
    }

    private void OpenMenu(HealthItem item)
    {
        if (this.FindAncestorOfType<SheetHost>() is not { } host)
        {
            return;
        }

        var actions = Actions(item);
        if (actions.Count == 0)
        {
            return;
        }

        host.Show(ActionMenu.Create(item.Title, Describe(item), null, [actions], host, _model.Messages));
    }

    private List<MenuAction> Actions(HealthItem item)
    {
        MenuAction Run(string label, string glyph, Action action, bool destructive = false) => new(label, glyph, () =>
        {
            action();
            return null;
        }, IsDestructive: destructive);

        return item.Category switch
        {
            HealthCategory.NoTags =>
            [
                Run(HealthTexts.EditTags, Icons.Info, () => _model.EditTags(item)),
                Run(HealthTexts.Recognize, Icons.Search, () => _ = _model.RecognizeAsync(item)),
            ],
            HealthCategory.NoCover when item.Note == HealthNote.ServiceUnavailable =>
            [
                Run(HealthTexts.Retry, Icons.Refresh, () => _ = _model.RetryCoverAsync(item)),
                Run(HealthTexts.ChooseCover, Icons.Album, () => _model.ChooseCover(item)),
            ],
            HealthCategory.NoCover =>
            [
                Run(HealthTexts.ChooseCover, Icons.Album, () => _model.ChooseCover(item)),
            ],
            HealthCategory.Broken when item.Note == HealthNote.Rechecking => [],
            HealthCategory.Broken when item.TrackId is null =>
            [
                Run(HealthTexts.FindCopy, Icons.Search, () => _model.FindCopy(item)),
                Run(HealthTexts.CheckAgain, Icons.Refresh, () => _ = _model.CheckAgainAsync(item)),
                Run(HealthTexts.ToTrash, Icons.Delete, () => _ = _model.TrashFileAsync(item), destructive: true),
            ],
            HealthCategory.Broken =>
            [
                Run(HealthTexts.FindBetterCopy, Icons.Search, () => _model.FindBetterCopy(item)),
                Run(HealthTexts.CheckAgain, Icons.Refresh, () => _ = _model.CheckAgainAsync(item)),
                Run(HealthTexts.ToTrash, Icons.Delete, () => _ = _model.TrashAsync(item), destructive: true),
            ],
            HealthCategory.Upscale =>
            [
                Run(HealthTexts.FindBetterCopy, Icons.Search, () => _model.FindBetterCopy(item)),
                Run(HealthTexts.HideForFile, Icons.Block, () => _ = _model.HideAsync(item)),
            ],
            HealthCategory.BelowTarget =>
            [
                Run(HealthTexts.FindBetterCopy, Icons.Search, () => _model.FindBetterCopy(item)),
            ],
            HealthCategory.Unsupported =>
            [
                Run(HealthTexts.FindCopy, Icons.Search, () => _model.FindCopy(item)),
                Run(HealthTexts.Hide, Icons.Block, () => _ = _model.HideAsync(item)),
            ],
            HealthCategory.LegacyTags =>
            [
                Run(HealthTexts.FixTags, Icons.Refresh, () => _ = _model.FixTagsAsync([item])),
                Run(HealthTexts.EditTags, Icons.Info, () => _model.EditTags(item)),
            ],
            HealthCategory.NoLyrics =>
            [
                Run(HealthTexts.FindLyrics, Icons.Lyrics, () => _ = _model.FindLyricsAsync(item.TrackId is { } track ? [track] : [])),
            ],
            _ => [],
        };
    }

    private void OpenGroup(DuplicateGroup group)
    {
        if (this.FindAncestorOfType<SheetHost>() is { } host)
        {
            host.Show(DuplicateGroupSheet.Create(group, _model, host));
        }
    }
}
