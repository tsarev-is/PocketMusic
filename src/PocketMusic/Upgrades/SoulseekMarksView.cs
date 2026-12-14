using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Upgrades;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Settings;
using PocketMusic.Shell;
using PocketMusic.Texts;
using PocketMusic.ViewModels;

namespace PocketMusic.Upgrades;

/// <summary>
/// «Отметки Soulseek»: the consent of its own and the list «Отмеченные для улучшения».
/// </summary>
public sealed partial class SoulseekMarksViewModel(SoulseekMarks marks, ILogger<SoulseekMarksViewModel> logger) : ObservableObject
{
    /// <summary>
    /// The marked tracks.
    /// </summary>
    [ObservableProperty]
    public partial IReadOnlyList<MarkedTrack> Tracks { get; private set; } = [];

    /// <summary>
    /// Whether the searches are allowed.
    /// </summary>
    [ObservableProperty]
    public partial bool Enabled { get; private set; }

    /// <summary>
    /// Whether the app switched them off for their low yield.
    /// </summary>
    [ObservableProperty]
    public partial bool LowYield { get; private set; }

    /// <summary>
    /// Whether the list is read.
    /// </summary>
    [ObservableProperty]
    public partial bool Loaded { get; private set; }

    /// <summary>
    /// Whether the first reading failed: the page offers to read again.
    /// </summary>
    [ObservableProperty]
    public partial bool Failed { get; private set; }

    internal void StartObserving()
    {
        marks.Changed += OnChanged;
        _ = RefreshAsync();
    }

    internal void StopObserving() => marks.Changed -= OnChanged;

    internal Task SetEnabledAsync(bool enabled) => RunAsync(() => marks.SetEnabledAsync(enabled));

    internal Task UnmarkAsync(long trackId) => RunAsync(() => marks.MarkAsync(trackId, false));

    internal async Task RefreshAsync()
    {
        if (!await RunAsync(ReadAsync).ConfigureAwait(false)) UiThread.Run(() => Failed = !Loaded);
    }

    private async Task ReadAsync()
    {
        await marks.Ready.ConfigureAwait(false);
        var tracks = await marks.ListAsync().ConfigureAwait(false);
        UiThread.Run(() =>
        {
            Enabled = marks.Enabled;
            LowYield = marks.StoppedForYield;
            Tracks = tracks;
            Loaded = true;
            Failed = false;
        });
    }

    private async Task<bool> RunAsync(Func<Task> action)
    {
        try
        {
            await action().ConfigureAwait(false);
            return true;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            logger.LogWarning(exception, "The Soulseek marks could not be read or changed.");
            return false;
        }
    }

    private void OnChanged() => _ = RefreshAsync();
}

/// <summary>
/// The page «Отметки Soulseek».
/// </summary>
public sealed class SoulseekMarksView : UserControl
{
    private readonly SoulseekMarksViewModel _model;
    private readonly ObservableCollection<object> _items = [];

    private sealed class Header;

    /// <summary>
    /// Initializes a new instance of the <see cref="SoulseekMarksView"/> class.
    /// </summary>
    /// <param name="model">
    /// The view model.
    /// </param>
    public SoulseekMarksView(SoulseekMarksViewModel model)
    {
        _model = model;
        var enabled = SettingsLayout.Toggle(UpgradeTexts.MarksAllow, () =>
        {
            if (model.Enabled)
                _ = model.SetEnabledAsync(false);
            else
                AskConsent();
        });
        enabled.Name = "MarksEnabled";
        var heading = SettingsLayout.Heading(UpgradeTexts.MarksList, "Title2", 2);
        var empty = new EmptyState(Icons.Search, UpgradeTexts.MarksEmpty, UpgradeTexts.MarksEmptyText);
        var error = SettingsLayout.ReadError(model.RefreshAsync);
        var top = new StackPanel { Spacing = 16, Children = { enabled, heading, empty, error } };
        _items.Add(new Header());

        // The switch and the heading scroll with the rows as the first item.
        Content = SettingsLayout.PageWithList(UpgradeTexts.Marks, SettingsLayout.VirtualRows(new ItemsControl { Name = "MarkedTracks", ItemsSource = _items },
            item => item switch
            {
                MarkedTrack track => TrackRow(track),
                Header => Place(top),
                _ => null,
            }));
        ViewLifetime.Observe(this, model, _ =>
        {
            enabled.IsOn = model.Enabled;
            enabled.Description = model.LowYield ? UpgradeTexts.MarksLowYield : UpgradeTexts.MarksHint;
            Show(model.Tracks);
            heading.IsVisible = model.Tracks.Count > 0;
            empty.IsVisible = model.Loaded && model.Tracks.Count == 0;
            error.IsVisible = model.Failed;

            // Its state is not known either.
            enabled.IsVisible = !model.Failed;
        });
        ViewLifetime.While(this, model.StartObserving, model.StopObserving);
    }

    // Changes only the rows that changed: the others keep their place and the focus.
    private void Show(IReadOnlyList<MarkedTrack> tracks)
    {
        var kept = tracks.Select(track => track.TrackId).ToHashSet();
        for (var i = 0; i < tracks.Count; i++)
        {
            while (i + 1 < _items.Count && _items[i + 1] is MarkedTrack shown && !kept.Contains(shown.TrackId))
                _items.RemoveAt(i + 1);
            if (i + 1 == _items.Count)
                _items.Add(tracks[i]);
            else if (!tracks[i].Equals(_items[i + 1]))
                _items[i + 1] = tracks[i];
        }

        while (_items.Count > tracks.Count + 1)
            _items.RemoveAt(_items.Count - 1);
    }

    // The header shown again after it was scrolled away leaves its old place first.
    private static Border Place(Control header)
    {
        if (header.Parent is Border previous)
            previous.Child = null;
        return new Border { Child = header, Padding = new Thickness(0, 0, 0, 8) };
    }

    private SettingsRow TrackRow(MarkedTrack track)
    {
        var row = new SettingsRow(track.Title)
        {
            Description = string.Join(" · ", new[] { track.Artist, UpgradeTexts.MarkStatus(track.State) }.Where(part => part.Length > 0)),
        };
        row.SetAction(Ui.IconButton(Icons.Close, $"{UpgradeTexts.Unmark}, {track.Title}", () => _ = _model.UnmarkAsync(track.TrackId)));
        return row;
    }

    private void AskConsent()
    {
        if (this.FindAncestorOfType<SheetHost>() is not { } host)
            return;
        var body = new StackPanel
        {
            Name = "MarksConsent",
            Spacing = 12,
            Children =
            {
                SettingsLayout.Text(UpgradeTexts.MarksConsentSends), SettingsLayout.Text(UpgradeTexts.MarksConsentWhen),
                SettingsLayout.Text(UpgradeTexts.MarksConsentPress),
            },
        };
        var allow = SettingsLayout.Button(UpgradeTexts.MarksAllow, () =>
        {
            host.TryCloseTop();
            _ = _model.SetEnabledAsync(true);
        }, "primary");
        allow.Name = "MarksConsentAllow";
        var later = SettingsLayout.Button(UpgradeTexts.NotNow, () => host.TryCloseTop(), "link");
        host.Show(new BottomSheet(SettingsLayout.Heading(UpgradeTexts.Marks), body, new StackPanel { Spacing = 4, Children = { allow, later } }));
    }
}
