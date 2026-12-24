using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input.TextInput;
using Avalonia.Layout;
using Avalonia.VisualTree;
using PocketMusic.Core.Recommendations.Control;
using PocketMusic.Core.Text;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.NetworkTracks;
using PocketMusic.Player;
using PocketMusic.Resources;
using PocketMusic.Settings;
using PocketMusic.Shell;
using PocketMusic.Texts;

namespace PocketMusic.Recommendations;

/// <summary>
/// The cards of the page «Рекомендации»: what plays, the filters with «Не играть никогда», and «Сбросить профиль».
/// </summary>
internal sealed class RecommendationSettingsGroup : StackPanel
{
    private readonly RecommendationSettingsViewModel _model;
    private readonly SettingsRow _novelty, _versions, _languages, _years, _voice, _never, _reset;

    internal RecommendationSettingsGroup(RecommendationSettingsViewModel model)
    {
        _model = model;
        Name = "RecommendationSettings";
        Spacing = 12;
        _novelty = Row(RecommendationTexts.NoveltyTitle, "NoveltyRow", OpenNovelty);
        _novelty.PlaceValueBelowLabel = true;
        _versions = Row(RecommendationTexts.Versions, "VersionsRow", OpenVersions);
        _versions.PlaceValueBelowLabel = true;
        _languages = Row(RecommendationTexts.Languages, "LanguagesRow", OpenLanguages);
        _languages.PlaceValueBelowLabel = true;
        _years = Row(RecommendationTexts.Years, "YearsRow", OpenYears);
        _voice = Row(RecommendationTexts.Voice, "VoiceRow", OpenVoice);
        _never = Row(RecommendationTexts.NeverPlay, "NeverRow", model.OpenNever);
        _reset = new SettingsRow(RecommendationTexts.Reset, Strings.SettingsAction, OpenReset) { Name = "ResetProfileRow", IsAction = true };
        // Whether somebody sings is known from the analysis of the sound.
        _voice.IsVisible = HostFeatures.Current.AnalyzesMusic;
        var playing = HostFeatures.Current.PlaysNetworkTracks
            ? new SettingsCard(_novelty, NetworkTrackSettingsRows.Mode(model.Actions.Settings, model.Actions.RunAsync, NetworkTrackTexts.Title),
                NetworkTrackSettingsRows.KeepReplayed(model.Actions.Settings, model.Actions.RunAsync))
            : new SettingsCard(_novelty);
        Children.AddRange([playing, SettingsLayout.SectionHeading(Strings.Settings_Filters),
            new SettingsCard(_versions, _languages, _years, _voice, _never), new SettingsCard(_reset)]);
        if (model.Sound is { } analysis)
        {
            var sound = Row(SoundTexts.Title, "SoundAnalysisRow", model.OpenSound);
            sound.PlaceValueBelowLabel = true;
            playing.Children.Add(sound);
            void ShowStatus() => sound.Value = analysis.Status;
            ShowStatus();
            ViewLifetime.Observe(this, analysis, _ => ShowStatus());
            ViewLifetime.While(this, analysis.StartObserving, analysis.StopObserving);
        }

        Refresh();
        ViewLifetime.Observe(this, model, _ => Refresh());
        ViewLifetime.While(this, model.StartObserving, model.StopObserving);
    }

    private static SettingsRow Row(string label, string name, Action open) => new(label, Strings.SettingsChoice, open) { Name = name };

    private void Refresh()
    {
        var preferences = _model.Preferences;
        _novelty.Value = RecommendationTexts.Novelty(_model.Novelty);
        _versions.Value = preferences.ExcludedVersions.Count == 0 ? RecommendationTexts.NothingExcluded
            : string.Join(", ", RecommendationSettings.Versions.Where(preferences.ExcludedVersions.Contains).Select(RecommendationTexts.Version));
        _languages.Value = preferences.Languages.Count == 0 ? RecommendationTexts.AllLanguages
            : string.Join(", ", RecommendationSettings.Languages.Where(preferences.Languages.Contains).Select(RecommendationTexts.Language));
        _years.Value = RecommendationTexts.YearRange(preferences.YearFrom, preferences.YearTo);
        _voice.Value = RecommendationTexts.VoiceName(preferences.Voice);
        _never.Value = _model.Never is { } never ? TextFormat.Number(never.Count) : null;
    }

    private SheetHost? Host => this.FindAncestorOfType<SheetHost>();

    private void OpenNovelty()
    {
        if (Host is not { } host)
        {
            return;
        }

        var slider = new NoveltySlider(_model.Actions.Settings, _model.Actions.Run);
        var sheet = new BottomSheet(SettingsLayout.Heading(RecommendationTexts.NoveltyTitle),
            new StackPanel { Spacing = 8, Children = { SettingsLayout.Text(RecommendationTexts.NoveltyHint), slider } });
        slider.StandIn(sheet);
        host.Show(sheet, _novelty.FocusTarget);
    }

    private void OpenVersions()
    {
        var excluded = _model.Preferences.ExcludedVersions.ToHashSet(StringComparer.Ordinal);
        Choose(_versions, RecommendationTexts.Versions, null, RecommendationSettings.Versions.Select(version => (RecommendationTexts.Version(version), excluded.Contains(version),
            (Func<bool, Task>)(on =>
            {
                _ = on ? excluded.Add(version) : excluded.Remove(version);
                return _model.SetVersionsAsync(excluded);
            }))));
    }

    private void OpenLanguages()
    {
        var chosen = _model.Preferences.Languages.ToHashSet();
        if (chosen.Count == 0)
        {
            chosen.UnionWith(RecommendationSettings.Languages);
        }

        Choose(_languages, RecommendationTexts.Languages, RecommendationTexts.UnknownLanguageHint,
            RecommendationSettings.Languages.Select(language => (RecommendationTexts.Language(language), chosen.Contains(language), (Func<bool, Task>)(on =>
            {
                _ = on ? chosen.Add(language) : chosen.Remove(language);

                // Without a single language there is nothing to filter by: the same as all.
                return _model.SetLanguagesAsync(chosen);
            }))));
    }

    private void Choose(SettingsRow row, string title, string? hint, IEnumerable<(string Label, bool On, Func<bool, Task> Set)> options)
    {
        if (Host is not { } host)
        {
            return;
        }

        var body = new StackPanel();
        if (hint is not null)
        {
            body.Children.Add(SettingsLayout.Text(hint, "Subhead"));
        }

        foreach (var option in options)
        {
            var check = Ui.CheckRow(option.Label, option.On);
            AutomationProperties.SetName(check, option.Label);
            check.IsCheckedChanged += async (_, _) => await option.Set(check.IsChecked == true);
            body.Children.Add(check);
        }

        host.Show(new BottomSheet(SettingsLayout.Heading(title), body), row.FocusTarget);
    }

    private void OpenVoice()
    {
        if (Host is not { } host)
        {
            return;
        }

        var body = new StackPanel { Name = "VoiceChoices", Spacing = 8, Children = { SettingsLayout.Text(RecommendationTexts.UnknownVoiceHint, "Subhead") } };
        foreach (var voice in Enum.GetValues<VoiceFilter>())
        {
            var label = RecommendationTexts.VoiceName(voice);
            var option = new RadioButton
            {
                Content = SettingsLayout.Text(label), IsChecked = _model.Preferences.Voice == voice, GroupName = "Voice", HorizontalAlignment = HorizontalAlignment.Stretch,
            };
            option.Classes.Add("choice");
            AutomationProperties.SetName(option, label);
            option.Click += async (_, _) =>
            {
                host.TryCloseTop();
                await _model.SetVoiceAsync(voice);
            };
            body.Children.Add(option);
        }

        host.Show(new BottomSheet(SettingsLayout.Heading(RecommendationTexts.Voice), body), _voice.FocusTarget);
    }

    private void OpenYears()
    {
        if (Host is not { } host)
        {
            return;
        }

        var preferences = _model.Preferences;
        var from = YearBox(RecommendationTexts.YearFrom, preferences.YearFrom, "YearFrom");
        var to = YearBox(RecommendationTexts.YearTo, preferences.YearTo, "YearTo");
        var error = SettingsLayout.Text(RecommendationTexts.YearsInvalid);
        error.Role(TextBlock.ForegroundProperty, "State.Error");
        error.IsVisible = false;
        AutomationProperties.SetLiveSetting(error, AutomationLiveSetting.Polite);
        var save = new Button { Name = "SaveYears", Content = RecommendationTexts.Save, HorizontalAlignment = HorizontalAlignment.Stretch };
        save.Classes.Add("primary");
        AutomationProperties.SetName(save, RecommendationTexts.Save);
        save.Click += async (_, _) =>
        {
            if (!Year(from.Text, out var first) || !Year(to.Text, out var last) || first > last)
            {
                error.IsVisible = true;
                from.Error(error.Text);
                to.Error(error.Text);
                return;
            }

            host.TryCloseTop();
            await _model.SetYearsAsync(first, last);
        };
        foreach (var field in new[] { from, to })
        {
            field.SubmitWith(save);
            field.TextChanging += (_, _) =>
            {
                if (!error.IsVisible) return;
                error.IsVisible = false;
                from.Error(null);
                to.Error(null);
            };
        }
        var clear = SettingsLayout.Button(RecommendationTexts.AnyYears, async () =>
        {
            host.TryCloseTop();
            await _model.SetYearsAsync(null, null);
        });
        host.Show(new BottomSheet(SettingsLayout.Heading(RecommendationTexts.Years),
            new StackPanel { Spacing = 8, Children = { SettingsLayout.Text(RecommendationTexts.UnknownYearHint, "Subhead"), from, to, error } },
            new StackPanel { Children = { save, clear } }), _years.FocusTarget);
        from.Focus();
    }

    private static TextBox YearBox(string label, int? year, string name)
    {
        var box = new TextBox { Name = name, PlaceholderText = label, Text = year?.ToString(CultureInfo.InvariantCulture), MaxLength = 4 };
        TextInputOptions.SetContentType(box, TextInputContentType.Digits);
        AutomationProperties.SetName(box, label);
        return box;
    }

    // An empty field is no limit.
    private static bool Year(string? text, out int? year)
    {
        year = null;
        if (string.IsNullOrWhiteSpace(text))
        {
            return true;
        }

        year = text.Trim().Length == 4 && int.TryParse(text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number >= 1000 ? number : null;
        return year is not null;
    }

    private void OpenReset()
    {
        if (Host is not { } host)
        {
            return;
        }

        var confirm = SettingsLayout.Button(RecommendationTexts.Reset, async () =>
        {
            if (host.TryCloseTop())
            {
                await _model.ResetAsync();
            }
        }, "secondary");
        confirm.Name = "ConfirmReset";
        confirm.Role(Button.BackgroundProperty, "State.Error");
        if (confirm.Content is TextBlock label)
        {
            label.Role(TextBlock.ForegroundProperty, "Bg.Base");
        }

        var cancel = SettingsLayout.Button(RecommendationTexts.Cancel, () => host.TryCloseTop());
        cancel.Name = "CancelReset";
        host.Show(new BottomSheet(SettingsLayout.Heading(RecommendationTexts.ResetQuestion), SettingsLayout.Text(RecommendationTexts.ResetText),
            new StackPanel { Children = { confirm, cancel } }), _reset.FocusTarget);
    }
}

/// <summary>
/// The page «Не играть никогда»: the excluded artists, tracks and styles, each with «Вернуть».
/// </summary>
internal sealed class NeverListView : UserControl
{
    private readonly RecommendationSettingsViewModel _model;
    private readonly StackPanel _rows = new() { Name = "NeverRows", Margin = new Thickness(16, 8, 16, 24) };

    internal NeverListView(RecommendationSettingsViewModel model)
    {
        _model = model;
        Name = "NeverList";
        Content = SettingsLayout.PageWithList(RecommendationTexts.NeverPlay, new ScrollViewer { Content = _rows });
        Refresh();
        ViewLifetime.Observe(this, model, property =>
        {
            if (property is null or nameof(RecommendationSettingsViewModel.Never))
            {
                Refresh();
            }
        });
        ViewLifetime.While(this, model.StartObserving, model.StopObserving);
    }

    private void Refresh()
    {
        if (_model.Never is not { } never)
        {
            return;
        }

        _rows.Children.Clear();
        if (never.Count == 0)
        {
            _rows.Children.Add(new EmptyState(Icons.Block, RecommendationTexts.NeverEmpty, RecommendationTexts.NeverEmptyHint) { Margin = new Thickness(8, 48) });
            return;
        }

        foreach (var target in never)
        {
            var row = new SettingsRow(target.Name) { Name = "NeverItem", Description = RecommendationTexts.NeverKind(target) };
            var back = SettingsLayout.TextAction(RecommendationTexts.Return, async () => await _model.AllowAsync(target));
            AutomationProperties.SetName(back, $"{RecommendationTexts.Return}, {target.Name}");
            row.SetAction(back);
            _rows.Children.Add(row);
        }
    }
}
