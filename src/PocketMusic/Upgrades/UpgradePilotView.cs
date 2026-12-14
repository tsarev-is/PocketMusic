using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using PocketMusic.Core.Presentation;
using PocketMusic.Home;
using PocketMusic.Player;
using Avalonia.VisualTree;
using PocketMusic.Core.Upgrades;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Resources;
using PocketMusic.Settings;
using PocketMusic.Shell;
using PocketMusic.Texts;

namespace PocketMusic.Upgrades;

/// <summary>
/// The page «Проба улучшений».
/// </summary>
public sealed class UpgradePilotView : UserControl
{
    private readonly UpgradePilotViewModel _model;
    private readonly ItemsControl _rows;
    private readonly TextBlock _chosen = SettingsLayout.Text("", "Headline");
    private readonly StackPanel _footer = new() { Name = "PilotFooter", Spacing = 8, Margin = new Thickness(16, 8, 16, 16) };
    private Button? _confirm;

    /// <summary>
    /// Initializes a new instance of the <see cref="UpgradePilotView"/> class.
    /// </summary>
    /// <param name="model">
    /// The view model.
    /// </param>
    public UpgradePilotView(UpgradePilotViewModel model)
    {
        _model = model;
        _chosen.Name = "PilotChosen";
        AutomationProperties.SetLiveSetting(_chosen, AutomationLiveSetting.Polite);
        _rows = new ItemsControl { Name = "PilotRows" };
        DockPanel.SetDock(_footer, Dock.Bottom);
        var scroll = SettingsLayout.VirtualRows(_rows, MakeRow);
        Player.ScrollIndicator.ShowWhileScrolling(scroll);
        Content = SettingsLayout.PageWithContent(UpgradeTexts.Pilot, new DockPanel { Children = { _footer, scroll } });
        ViewLifetime.Observe(this, model, Update);
        ViewLifetime.While(this, model.StartObserving, model.StopObserving);
    }

    private void Update(string? property)
    {
        switch (property)
        {
            case nameof(UpgradePilotViewModel.Chosen):
                _chosen.Text = _model.Chosen;
                return;
            case nameof(UpgradePilotViewModel.CanConfirm):
                if (_confirm is not null)
                {
                    _confirm.IsEnabled = _model.CanConfirm;
                    _footer.IsVisible = _model.CanConfirm || _model.Busy;
                }
                return;
            case nameof(UpgradePilotViewModel.Busy):
                _footer.IsEnabled = !_model.Busy;
                return;
            case nameof(UpgradePilotViewModel.Candidates):
                // The status that follows the list draws the page once.
                return;
        }

        _chosen.Text = _model.Chosen;
        _confirm = null;
        _footer.Children.Clear();
        var rows = new List<object>();
        if (_model.Failed)
            rows.Add(UpgradeTexts.Failed);
        else if (_model.Choosing)
            Choose(rows);
        else if (_model.Status is { } status)
            Show(rows, status);
        _rows.ItemsSource = rows;
        _footer.IsVisible = _confirm is null ? _footer.Children.Count > 0 : _model.CanConfirm;
    }

    private void Choose(List<object> rows)
    {
        if (_model.Candidates.Count == 0)
        {
            rows.Add(new EmptyState(Icons.MusicNote, UpgradeTexts.NothingBelow, UpgradeTexts.NothingBelowText));
            return;
        }

        rows.Add(UpgradeTexts.PilotIntro);
        rows.Add(UpgradeTexts.PilotLimits);
        rows.Add(_chosen);
        rows.AddRange(_model.Candidates);
        _confirm = SettingsLayout.Button(UpgradeTexts.ConfirmList, () => _ = _model.ConfirmAsync(), "primary");
        _confirm.Name = "PilotConfirm";
        _confirm.HorizontalAlignment = HorizontalAlignment.Stretch;
        _confirm.IsEnabled = _model.CanConfirm;
        _footer.Children.Add(_confirm);
    }

    private void Show(List<object> rows, PilotStatus status)
    {
        rows.Add(new SettingsRow(UpgradeTexts.Stage(status)) { Name = "PilotStage" });
        switch (status.Stage)
        {
            case PilotStage.AwaitsCheck:
                rows.Add(UpgradeTexts.AwaitsCheckText);
                break;
            case PilotStage.NeedsConsent:
                rows.Add(UpgradeTexts.PilotLimits);
                AddButton("PilotAllow", UpgradeTexts.Allow, AskConsent, "primary");
                AddButton("PilotChange", UpgradeTexts.ChangeList, () => _ = _model.ChangeListAsync(), "text");
                break;
            case PilotStage.Measuring or PilotStage.Running:
                rows.Add(UpgradeTexts.PilotLimits);
                rows.Add(new SettingsRow(Strings.Upgrades_TodayLabel) { Value = UpgradeTexts.Today(status.Today), PlaceValueBelowLabel = true });
                if (status.Stage == PilotStage.Running)
                    Report(rows, status);
                AddButton("PilotStop", UpgradeTexts.Stop, () => _ = _model.StopAsync(), "secondary");
                break;
            case PilotStage.Finished:
                rows.Add(SettingsLayout.Heading(UpgradeTexts.Report, "Title2", 2));
                Report(rows, status);
                AddButton("PilotClose", UpgradeTexts.CloseReport, () => _ = _model.CloseAsync(), "secondary");
                break;
        }
    }

    private static void Report(List<object> rows, PilotStatus status)
    {
        var report = status.Report;
        foreach (var route in report.Routes)
        {
            rows.Add(new SettingsRow(UpgradeTexts.Route(route.Route))
            {
                Name = "PilotRoute" + route.Route, Description = UpgradeTexts.Counts(route), Value = UpgradeTexts.Yield(route), PlaceValueBelowLabel = true,
            });
            if (status.Decisions.FirstOrDefault(d => d.Route == route.Route) is { } decision)
                rows.Add(new SettingsRow(UpgradeTexts.Decision) { Name = "PilotDecision" + route.Route, Value = UpgradeTexts.Decide(decision), PlaceValueBelowLabel = true });
        }

        rows.Add(new SettingsRow(Strings.Upgrades_SpeedLabel) { Name = "PilotSpeed", Value = UpgradeTexts.Speed(report), PlaceValueBelowLabel = true });
    }

    private void AddButton(string name, string label, Action run, string style)
    {
        var button = SettingsLayout.Button(label, run, style);
        button.Name = name;
        _footer.Children.Add(button);
    }

    private Control MakeRow(object? row) => row switch
    {
        // A control shown again after the list was drawn anew leaves its old place first.
        Control control => Detached(control),
        string text => new Border { Child = SettingsLayout.Text(text), Padding = new Thickness(0, 8) },
        PilotCandidate track => CandidateRow(track),
        _ => new Control(),
    };

    private static Control Detached(Control control)
    {
        if (control.Parent is Border previous)
            previous.Child = null;
        return new Border { Child = control, Padding = control is TextBlock ? new Thickness(0, 8) : default };
    }

    private CheckBox CandidateRow(PilotCandidate track)
    {
        var details = string.Join(" · ", new[] { track.Artist, track.Format, track.FromClip ? Strings.Upgrades_FromClip : null }.Where(part => !string.IsNullOrEmpty(part)));
        var row = new TrackRow
        {
            Model = new(track.Title, track.Artist, track.Format, TimeSpan.Zero) { Status = details },
            ArtworkFallback = ArtworkPlaceholders.ForTrack(track.TrackId, null),
        };
        if (Ui.Service<ITrackInfoSource>() is { } library)
        {
            var cover = new OwnedCover(row.ArtworkSlot, async id =>
            {
                var item = (await library.GetTracksAsync([id])).GetValueOrDefault(id);
                return item?.ArtworkHash is { } hash ? await library.LoadCoverAsync(hash, 160) : null;
            });
            row.AttachedToVisualTree += (_, _) => cover.Show(track.TrackId);
            row.DetachedFromVisualTree += (_, _) => cover.Dispose();
        }
        var check = row.AsChoice(track.Title + ", " + details, _model.IsChosen(track.TrackId));
        check.IsCheckedChanged += (_, _) => _model.Choose(track.TrackId, check.IsChecked == true);
        return check;
    }

    private void AskConsent()
    {
        if (this.FindAncestorOfType<SheetHost>() is not { } host)
            return;
        var body = new StackPanel
        {
            Name = "PilotConsent",
            Spacing = 12,
            Children =
            {
                SettingsLayout.Text(UpgradeTexts.ConsentSends), SettingsLayout.Text(UpgradeTexts.ConsentGood), SettingsLayout.Text(UpgradeTexts.ConsentSwap),
                SettingsLayout.Text(UpgradeTexts.PilotLimits), SettingsLayout.Text(UpgradeTexts.ConsentStop),
            },
        };
        var allow = SettingsLayout.Button(UpgradeTexts.Allow, () =>
        {
            host.TryCloseTop();
            _ = _model.AllowAsync();
        }, "primary");
        allow.Name = "PilotConsentAllow";
        var later = SettingsLayout.Button(UpgradeTexts.NotNow, () => host.TryCloseTop(), "link");
        host.Show(new BottomSheet(SettingsLayout.Heading(UpgradeTexts.ConsentTitle), body, new StackPanel { Spacing = 4, Children = { allow, later } }));
    }
}
