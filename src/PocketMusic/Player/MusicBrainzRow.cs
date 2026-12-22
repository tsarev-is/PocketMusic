using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia;
using Avalonia.Layout;
using Avalonia.Threading;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Metadata.Enrichment;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Resources;
using PocketMusic.Texts;

namespace PocketMusic.Player;

/// <summary>
/// The MusicBrainz row of the sheet «О треке»: the state of the track's enrichment and the action that fits it.
/// </summary>
internal sealed class MusicBrainzRow : StackPanel
{
    private readonly MusicBrainzRowModel _model;
    private EnrichmentStatus _status;
    private bool _busy;
    private bool _stale;
    private bool _failed;
    private int _version;

    /// <summary>
    /// Creates the row.
    /// </summary>
    /// <param name="model">
    /// The state and the actions.
    /// </param>
    public MusicBrainzRow(MusicBrainzRowModel model)
    {
        _model = model;
        _status = model.Status;
        Name = "MusicBrainzRow";
        Spacing = 4;
        Render(model.Status);
    }

    /// <inheritdoc />
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);

        // The row shows what happens in the background (the portion finishes, the network comes back) while the sheet is open.
        _model.Actions.Changed += OnChanged;
        _ = RefreshAsync();
    }

    /// <inheritdoc />
    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _model.Actions.Changed -= OnChanged;
        base.OnDetachedFromVisualTree(e);
    }

    /// <summary>
    /// Gets the value of the «Статус» line.
    /// </summary>
    /// <param name="status">
    /// The state.
    /// </param>
    /// <returns>
    /// The value: <c>Найдено</c>.
    /// </returns>
    public static string StateText(EnrichmentStatus status) => status.Outcome switch
    {
        EnrichmentOutcome.Found => ShellTexts.MusicBrainzFound,
        EnrichmentOutcome.NotFound => ShellTexts.MusicBrainzNotFound,
        EnrichmentOutcome.Unavailable => ShellTexts.MusicBrainzUnavailable,
        EnrichmentOutcome.NeedsReview => ShellTexts.MusicBrainzNeedsReview,
        EnrichmentOutcome.Disabled => ShellTexts.MusicBrainzDisabled,
        EnrichmentOutcome.Kept => ShellTexts.MusicBrainzKept,
        _ => ShellTexts.MusicBrainzPending,
    };

    /// <summary>
    /// Gets the lines of the section: «Статус», and the identified recording and release once the track is matched.
    /// </summary>
    /// <param name="status">
    /// The state.
    /// </param>
    /// <returns>
    /// The label and value of every line, with the name of the value for the tests and accessibility.
    /// </returns>
    public static IReadOnlyList<(string Name, string Label, string Value)> Lines(EnrichmentStatus status)
    {
        var lines = new List<(string, string, string)> { ("MusicBrainzState", ShellTexts.MusicBrainzStatusLabel, StateText(status)) };
        if (status.Outcome == EnrichmentOutcome.Found)
        {
            if (status.RecordingMbid is { Length: > 0 } mbid)
            {
                var title = string.IsNullOrWhiteSpace(status.RecordingTitle) ? string.Empty : status.RecordingTitle + " ";
                lines.Add(("MusicBrainzRecording", ShellTexts.MusicBrainzRecordingLabel, title + "(" + (mbid.Length > 8 ? mbid[..8] : mbid) + ")"));
            }

            if (!string.IsNullOrWhiteSpace(status.Summary))
            {
                lines.Add(("MusicBrainzRelease", ShellTexts.MusicBrainzReleaseLabel, status.Summary));
            }

            if (status.CoverPending)
            {
                lines.Add(("MusicBrainzCoverState", ShellTexts.MusicBrainzCoverLabel, ShellTexts.MusicBrainzCoverOff));
            }
        }

        return lines;
    }

    private void OnChanged(object? sender, EventArgs e) => _ = RefreshAsync();

    /// <summary>
    /// Reads the state again and shows it; while an action of the owner runs, the state is read when the action ends.
    /// </summary>
    private async Task RefreshAsync()
    {
        try
        {
            // A state read before an action of the owner or another refresh was drawn is older than what is on screen: it is read again.
            var version = Volatile.Read(ref _version);
            var status = await _model.Actions.GetStatusAsync(_model.TrackId);
            var again = false;
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (_busy)
                {
                    _stale = true;
                }
                else if (_version != version)
                {
                    again = true;
                }
                else if (status is not null)
                {
                    Render(status);
                }
            });
            if (again)
            {
                await RefreshAsync();
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Ui.Service<ILoggerFactory>()?.CreateLogger<MusicBrainzRow>().LogWarning(exception, "The MusicBrainz row could not be refreshed.");
        }
    }

    private void Render(EnrichmentStatus status)
    {
        _status = status;
        _version++;
        Children.Clear();
        foreach (var (name, label, value) in Lines(status))
        {
            Children.Add(Line(name, label, value));
        }

        switch (status.Outcome)
        {
            case EnrichmentOutcome.NotFound or EnrichmentOutcome.Kept:
                Add("MusicBrainzSearchAgain", ShellTexts.MusicBrainzSearchAgain, SearchAgain);
                break;
            case EnrichmentOutcome.Disabled:
                Add("MusicBrainzEnable", ShellTexts.MusicBrainzEnable, Enable);
                break;
            case EnrichmentOutcome.Found when status.CoverPending:
                Add("MusicBrainzEnableCover", ShellTexts.MusicBrainzEnable, EnableCover);
                break;
            case EnrichmentOutcome.NeedsReview:
                for (var index = 0; index < status.Candidates.Count && index < Identifier.MaxCandidates; index++)
                {
                    var chosen = status.Candidates[index];
                    Add("MusicBrainzCandidate" + index, chosen.Label, () => Choose(chosen));
                }

                Add("MusicBrainzKeep", ShellTexts.MusicBrainzKeep, Keep);
                break;
        }

        if (_failed)
        {
            // Said until the next action: without it a button that could do nothing (no network) looks dead.
            var failure = Ui.Text(Strings.LibActionFailed, "Body", 3);
            failure.Name = "MusicBrainzFailure";
            AutomationProperties.SetLiveSetting(failure, AutomationLiveSetting.Polite);
            Children.Add(failure);
        }
    }

    /// <summary>
    /// A line in the two-column style of the other sections of the sheet: the label at the left, the value at the right.
    /// </summary>
    private static Grid Line(string name, string label, string value)
    {
        var row = new Grid { ColumnDefinitions = new("2*,3*"), ColumnSpacing = 12, MinHeight = 32 };
        var labelText = PlayerSheets.Whole(Ui.Text(label, "Body", 3));
        labelText.Role(TextBlock.ForegroundProperty, "Text.Secondary");
        labelText.VerticalAlignment = VerticalAlignment.Top;
        var valueText = PlayerSheets.Whole(Ui.Text(value, "Body", 4));
        valueText.Name = name;
        valueText.VerticalAlignment = VerticalAlignment.Top;
        row.Place(labelText, 0);
        row.Place(valueText, 1);
        AutomationProperties.SetName(row, label + ": " + value);
        return row;
    }

    private void Add(string name, string label, Action click)
    {
        var button = Ui.Button(label, click);
        button.Name = name;
        button.MinHeight = 48;
        button.HorizontalAlignment = HorizontalAlignment.Left;
        button.Role(Button.ForegroundProperty, "Accent");
        AutomationProperties.SetName(button, label);
        Children.Add(button);
    }

    private void SearchAgain() => Run(async () =>
    {
        await _model.Actions.SearchAgainAsync(_model.TrackId);
        return Pending();
    });

    private void Enable() => Run(() =>
    {
        _model.Actions.EnableMusicBrainz();
        return Task.FromResult<EnrichmentStatus?>(Pending());
    });

    private void EnableCover() => Run(async () =>
    {
        _model.Actions.EnableCoverArt();
        return await _model.Actions.GetStatusAsync(_model.TrackId);
    });

    private void Choose(EnrichmentCandidate candidate) => Run(async () =>
    {
        // The candidate is told by its recording and edition: the state may have changed since the row was drawn.
        var applied = await _model.Actions.ChooseAsync(_model.TrackId, candidate);
        var status = await _model.Actions.GetStatusAsync(_model.TrackId);
        _failed = !applied && status is { Outcome: EnrichmentOutcome.NeedsReview };
        return status;
    });

    private void Keep() => Run(async () =>
    {
        await _model.Actions.KeepAsync(_model.TrackId);
        return await _model.Actions.GetStatusAsync(_model.TrackId);
    });

    private EnrichmentStatus Pending() => new(_status.FileId, EnrichmentOutcome.Pending, null, []);

    /// <summary>
    /// Runs one action of the owner; a second tap while it runs is ignored, so that two actions never overlap.
    /// </summary>
    private async void Run(Func<Task<EnrichmentStatus?>> action)
    {
        if (_busy)
        {
            return;
        }

        _busy = true;
        _failed = false;
        _version++;
        try
        {
            var status = await action();
            _busy = false;
            if (status is not null)
            {
                Render(status);
            }

            if (_stale)
            {
                _stale = false;
                await RefreshAsync();
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _busy = false;
            _failed = true;
            Ui.Service<ILoggerFactory>()?.CreateLogger<MusicBrainzRow>().LogWarning(exception, "The MusicBrainz action failed.");
            Render(_status);
        }
    }
}
