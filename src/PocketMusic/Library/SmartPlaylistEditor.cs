using System.Globalization;
using System.Text.Json;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input.TextInput;
using Avalonia.Layout;
using CommunityToolkit.Mvvm.ComponentModel;
using PocketMusic.Core.Library.SmartPlaylists;
using PocketMusic.Core.Library.Ui;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Player;
using PocketMusic.Resources;
using PocketMusic.Search;
using PocketMusic.Shell;
using PocketMusic.Texts;

namespace PocketMusic.Library;

internal sealed partial class SmartPreview(SmartPlaylistService service, TimeProvider time) : ObservableObject
{
    [ObservableProperty] private string summary = "";
    private int revision;

    internal void Cancel() => revision++;

    internal void ShowInvalid() => Summary = Strings.Library_SmartCheckValues;

    internal async Task UpdateAsync(SmartRules? rules)
    {
        var request = ++revision;
        if (rules is null)
        {
            Summary = "";
            return;
        }
        await Task.Delay(TimeSpan.FromMilliseconds(300), time);
        if (request != revision) return;
        var total = await service.PreviewAsync(rules);
        if (request == revision)
            Summary = total.Count == 0 ? SmartPlaylistEditor.Empty : Loc.Format(Strings.Library_SmartMatches, total.Format(Section.Tracks));
    }
}

internal sealed class SmartPlaylistEditor
{
    internal static string Empty => Strings.Library_SmartEmpty;
    internal static string Create => Strings.Library_SmartCreate;

    private sealed record Template(Func<string> Name, params SmartRule[] Rules)
    {
        internal string Title => Name();
    }

    private static readonly Template RecentlyAdded = new(() => Strings.Library_SmartTemplateRecentlyAdded, SmartRule.Number("added", "within_days", 30));
    private static readonly Template[] Templates =
    [
        RecentlyAdded,
        new(() => Strings.Library_SmartTemplateForgottenLiked, new SmartRule("favorite", "is_true"), SmartRule.Number("last_played", "not_within_days", 30)),
        new(() => Strings.Library_SmartTemplateNeverPlayed, new SmartRule("last_played", "never")),
        new(() => Strings.Library_SmartTemplateFast, SmartRule.Number("bpm", "gte", 120)),
    ];

    private static Dictionary<string, string> Fields => new()
    {
        ["genre"] = Strings.Library_SmartFieldGenre, ["artist"] = Strings.Library_SmartFieldArtist, ["album"] = Strings.Library_SmartFieldAlbum, ["year"] = Strings.Library_SmartFieldYear,
        ["added"] = Strings.Library_SmartFieldAdded, ["last_played"] = Strings.Library_SmartFieldLastPlayed, ["plays"] = Strings.Library_SmartFieldPlays,
        ["favorite"] = Strings.Library_SmartFieldFavorite, ["format"] = Strings.Library_SmartFieldFormat, ["bitrate"] = Strings.Library_SmartFieldBitrate,
        ["duration"] = Strings.Library_SmartFieldDuration, ["bpm"] = Strings.Library_SmartFieldBpm, ["playlist"] = Strings.Library_SmartFieldPlaylist,
    };
    private static Dictionary<string, string> Labels => new()
    {
        ["is"] = Strings.Library_SmartIs, ["is_not"] = Strings.Library_SmartIsNot, ["contains"] = Strings.Library_SmartContains,
        ["between"] = Strings.Library_SmartBetween, ["gte"] = Strings.Library_SmartFrom, ["lte"] = Strings.Library_SmartTo, ["within_days"] = Strings.Library_SmartWithinDays,
        ["not_within_days"] = Strings.Library_SmartNotWithinDays, ["never"] = Strings.Library_SmartNever, ["is_true"] = Strings.Library_SmartYes, ["is_false"] = Strings.Library_SmartNo,
        ["none"] = Strings.Library_SmartNoLimit, ["tracks"] = Strings.Library_SmartTracks, ["minutes"] = Strings.Library_SmartMinutes, ["mb"] = Strings.Library_SmartMegabytes,
        ["random"] = Strings.Library_SmartRandom, ["most_played"] = Strings.Library_SmartMostPlayed, ["least_played"] = Strings.Library_SmartLeastPlayed,
        ["recently_added"] = Strings.Library_SmartRecentlyAdded, ["least_recent_played"] = Strings.Library_SmartLeastRecentPlayed,
        ["all"] = Strings.Library_SmartAllRules, ["any"] = Strings.Library_SmartAnyRule,
    };

    private sealed class Draft(SmartRule rule)
    {
        internal string Field = rule.Field;
        internal string Op = rule.Op;
        internal string Input = rule.Value is { ValueKind: JsonValueKind.Array } v ? v[0].ToString() : rule.Value?.ToString() ?? "";
        internal string Upper = rule.Value is { ValueKind: JsonValueKind.Array } range ? range[1].ToString() : "";
        internal string? Playlist;

        internal SmartRule Build()
        {
            if (Op is "never" or "is_true" or "is_false") return new(Field, Op);
            if (Field is "genre" or "artist" or "album" or "format") return SmartRule.Text(Field, Op, Input);
            static long Number(string text) => long.TryParse(text, out var n) ? n : -1;
            return SmartRule.Number(Field, Op, Number(Input), Op == "between" ? Number(Upper) : null);
        }
    }

    private readonly LibraryActions actions;
    private readonly long? id;
    private readonly SmartPreview preview;
    private readonly TextBox name = new() { PlaceholderText = ShellTexts.PlaylistName };
    private readonly StackPanel body = new() { Spacing = 12, Margin = new Thickness(0, 0, 16, 0) };
    private readonly StackPanel rulesPanel = new() { Spacing = 12 };
    private readonly StackPanel confirmation = new() { Spacing = 8, IsVisible = false };
    private readonly Dictionary<Template, Chip> templateChips = [];
    private readonly Button save;
    private readonly List<Draft> rows;
    private readonly string tempo;
    private Template? selectedTemplate;
    private string? suggestedName;
    private bool dirty;
    private string match;
    private string limit;
    private string amount;
    private string order;
    private SmartRules? current;

    private SmartPlaylistEditor(LibraryActions actions, ListRow? existing, SmartRules rules, int? coverage)
    {
        this.actions = actions;
        id = existing?.Id;
        dirty = existing is not null;
        selectedTemplate = existing is null ? RecentlyAdded : null;
        preview = new(actions.Smart, actions.Time);
        name.Text = existing?.Title ?? "";
        name.Name = "SmartName";
        name.TextChanging += (_, _) => EnableSave();
        rows = rules.Rules.Select(r => new Draft(r)).ToList();
        match = rules.Match;
        limit = rules.Limit.Kind;
        amount = limit == "none" ? "50" : rules.Limit.Value.ToString(CultureInfo.InvariantCulture);
        order = rules.Limit.Order;
        tempo = coverage is > 0 ? Loc.Format(Strings.Library_SmartTempoKnown, coverage) : Strings.Library_SmartNoTempo;
        save = Ui.Button(ShellTexts.Save, Save, "primary");
        save.Classes.Add("muted-disabled");
        save.HorizontalAlignment = HorizontalAlignment.Stretch;
        var templates = new WrapPanel { ItemSpacing = 8, LineSpacing = 8 };
        foreach (var template in Templates)
        {
            var chip = new Chip(template.Title, selected: template == selectedTemplate, wrapLabel: true);
            chip.SelectionChanged += _ => ChooseTemplate(template);
            templateChips.Add(template, chip);
            templates.Children.Add(chip);
        }
        var hint = name.RequiredName(save, Strings.LibNameHint, CheckValues);
        body.Children.AddRange([name, hint, Ui.Paragraph(Strings.Library_SmartTemplates, "Headline"), templates, confirmation, rulesPanel]);
    }

    internal static async Task OpenAsync(LibraryActions actions, ListRow? existing = null)
    {
        if (actions.Sheets is not { } host) return;
        var rules = existing is null ? new SmartRules("all", RecentlyAdded.Rules, new())
            : await actions.Smart.ReadAsync(existing.Id);
        if (rules is null) { actions.Notice(Strings.Library_SmartReadFailed); return; }
        var editor = new SmartPlaylistEditor(actions, existing, rules, await actions.Smart.TempoPercentAsync());
        foreach (var row in editor.rows.Where(r => r.Field == "playlist"))
        {
            row.Playlist = (await actions.ObjectAsync(new PlaylistRef(long.Parse(row.Input, CultureInfo.InvariantCulture))))?.Title;
            if (row.Playlist is null) row.Input = "";
        }
        editor.Show(host);
    }

    private void Show(SheetHost host)
    {
        var counter = Ui.Paragraph("", "Headline");
        counter.Name = "SmartCount";
        AutomationProperties.SetLiveSetting(counter, AutomationLiveSetting.Polite);
        preview.PropertyChanged += (_, _) => counter.Text = preview.Summary;
        var footer = new StackPanel { Spacing = 8, Children = { counter, save } };
        var sheet = new BottomSheet(PlayerSheets.Header(id is null ? Strings.Library_SmartPlaylist : Strings.Library_EditRules), body, footer)
        {
            FullHeight = true, VerticalAlignment = VerticalAlignment.Stretch, Name = "SmartEditor",
        };
        sheet.DetachedFromVisualTree += (_, _) => preview.Cancel();
        Render();
        host.Show(sheet);
        name.Focus();
    }

    private void CheckValues()
    {
        if (current is null) preview.ShowInvalid();
        else if (string.IsNullOrWhiteSpace(name.Text)) name.Focus();
    }

    private void Save()
    {
        if (current is not { } rules || string.IsNullOrWhiteSpace(name.Text)) return;
        save.IsEnabled = false;
        actions.Run(async () =>
        {
            try
            {
                var saved = await actions.Smart.SaveAsync(name.Text, rules, id);
                actions.Sheets?.TryCloseTop();
                if (id == null) actions.Open(new PlaylistRef(saved));
            }
            finally { EnableSave(); }
        });
    }

    private void EnableSave() => save.IsEnabled = current != null && !string.IsNullOrWhiteSpace(name.Text);

    private void Changed()
    {
        var count = limit == "none" ? 0 : int.TryParse(amount, out var value) ? value : -1;
        current = new(match, rows.Select(row => row.Build()).ToArray(), new(limit, count, order));
        try { current.Validate(); }
        catch (ArgumentException) { current = null; }
        EnableSave();
        actions.Run(() => preview.UpdateAsync(current));
    }

    private static Button Row(string text, Action click)
    {
        var button = Ui.Row(text, click);
        button.Content = Ui.Paragraph(text);
        button.HorizontalAlignment = HorizontalAlignment.Stretch;
        return button;
    }

    private Control Choice(string title, string selected, IEnumerable<string> options, Action<string> choose,
        Dictionary<string, string>? labels = null, bool editsRules = false)
    {
        labels ??= Labels;
        var menu = new StackPanel { IsVisible = false };
        var toggle = new SettingsRow(title, Strings.SettingsChoice, () =>
        {
            if (menu.Children.Count == 0)
                foreach (var option in options)
                    menu.Children.Add(Row(labels[option], () =>
                    {
                        if (option == selected)
                        {
                            menu.IsVisible = false;
                            return;
                        }
                        dirty |= editsRules;
                        choose(option);
                        Render();
                    }));
            menu.IsVisible = !menu.IsVisible;
        }) { Value = labels[selected], PlaceValueBelowLabel = true };
        return new StackPanel { Children = { toggle, menu } };
    }

    private void Render()
    {
        rulesPanel.Children.Clear();
        rulesPanel.Children.Add(Choice(Strings.Library_SmartMatch, match, ["all", "any"], v => match = v, editsRules: true));
        for (var i = 0; i < rows.Count; i++) AddRule(rows[i], i + 1);
        if (rows.Count < 100)
            rulesPanel.Children.Add(Ui.Button(Strings.Library_SmartAddRule, () =>
            {
                dirty = true;
                rows.Add(new(new("favorite", "is_true")));
                Render();
            }, "secondary"));
        rulesPanel.Children.Add(Choice(Strings.Library_SmartLimit, limit, ["none", "tracks", "minutes", "mb"], v => limit = v));
        if (limit != "none") rulesPanel.Children.Add(Input(Labels[limit], amount, v => amount = v, editsRules: false));
        rulesPanel.Children.Add(Choice(Strings.Library_SmartOrder, order, ["random", "most_played", "least_played", "recently_added", "least_recent_played"], v => order = v));
        Changed();
    }

    private void ChooseTemplate(Template template)
    {
        var chip = templateChips[template];
        chip.SetSelected(template == selectedTemplate);
        confirmation.IsVisible = false;
        confirmation.Children.Clear();
        if (!dirty)
        {
            if (template != selectedTemplate || string.IsNullOrWhiteSpace(name.Text)) ApplyTemplate(template);
            return;
        }

        var prompt = Ui.Paragraph(Strings.Library_SmartReplacePrompt, "Headline");
        AutomationProperties.SetLiveSetting(prompt, AutomationLiveSetting.Polite);
        var replace = Ui.Button(Strings.Library_SmartReplace, () => { ApplyTemplate(template); chip.Focus(); }, "primary");
        var cancel = Ui.Button(Strings.Cancel, () => { confirmation.IsVisible = false; chip.Focus(); }, "secondary");
        confirmation.Children.AddRange([prompt, new WrapPanel { ItemSpacing = 8, LineSpacing = 8, Children = { replace, cancel } }]);
        confirmation.IsVisible = true;
        cancel.Focus();
    }

    private void ApplyTemplate(Template template)
    {
        if (string.IsNullOrWhiteSpace(name.Text) || name.Text == suggestedName)
            name.Text = suggestedName = template.Title;
        if (selectedTemplate is { } previous) templateChips[previous].SetSelected(false);
        selectedTemplate = template;
        templateChips[template].SetSelected(true);
        confirmation.IsVisible = false;
        confirmation.Children.Clear();
        dirty = false;
        match = "all";
        rows.Clear();
        rows.AddRange(template.Rules.Select(r => new Draft(r)));
        Render();
    }

    private void AddRule(Draft row, int index)
    {
        var label = Loc.Format(Strings.Library_SmartRule, index);
        var fields = Fields;
        var field = fields[row.Field];
        var panel = new StackPanel { Spacing = 6 };
        panel.Children.Add(Choice(label, row.Field, fields.Keys, v =>
        {
            if (row.Field == v) return;
            row.Field = v;
            row.Op = SmartRule.Operations(v)[0];
            row.Input = row.Upper = "";
            row.Playlist = null;
        }, fields, editsRules: true));
        var operations = Labels;
        if (row.Field == "added")
            operations = new(Labels) { ["not_within_days"] = Strings.Library_SmartEarlier };
        panel.Children.Add(Choice(label + " · " + Strings.Library_SmartCondition, row.Op, SmartRule.Operations(row.Field), v => row.Op = v, operations, editsRules: true));
        if (row.Field == "bpm") panel.Children.Add(Ui.Paragraph(tempo, "Subhead"));
        if (row.Field is "genre" or "artist" or "album" or "playlist" or "format")
            AddLookup(panel, row, label + " · " + field);
        else if (row.Op is not ("never" or "is_true" or "is_false"))
        {
            var days = row.Field is "added" or "last_played";
            var unit = days ? Strings.Library_SmartDays : field;
            var lower = row.Op == "between" ? Strings.Library_SmartFrom : operations[row.Op];
            if (days) panel.Children.Add(Ui.Paragraph(unit, "Subhead"));
            if (row.Op == "between") panel.Children.Add(Ui.Paragraph(lower, "Subhead"));
            panel.Children.Add(Input($"{label} · {unit} · {lower}", row.Input, v => row.Input = v));
            if (row.Op == "between")
            {
                panel.Children.Add(Ui.Paragraph(Strings.Library_SmartTo, "Subhead"));
                panel.Children.Add(Input($"{label} · {unit} · {Strings.Library_SmartTo}", row.Upper, v => row.Upper = v));
            }
        }
        if (rows.Count > 1)
            panel.Children.Add(Row(Loc.Format(Strings.Library_SmartDeleteRule, index), () => { dirty = true; rows.Remove(row); Render(); }));
        rulesPanel.Children.Add(panel);
    }

    private TextBox Input(string title, string value, Action<string> write, bool editsRules = true)
    {
        var box = new TextBox { Text = value, PlaceholderText = title };
        TextInputOptions.SetContentType(box, TextInputContentType.Digits);
        AutomationProperties.SetName(box, title);
        box.SubmitWith(save, CheckValues);
        Watch(box, value, write, editsRules);
        return box;
    }

    private void Watch(TextBox box, string value, Action<string> write, bool editsRules = true)
    {
        box.TextChanging += (_, _) =>
        {
            var text = box.Text ?? "";
            if (text == value) return;
            value = text;
            dirty |= editsRules;
            write(text);
            Changed();
        };
    }

    private void AddLookup(StackPanel panel, Draft row, string label)
    {
        var playlist = row.Field == "playlist";
        var options = new WrapPanel();
        var search = new SearchField("SmartLookup", label) { Margin = new Thickness(0) };
        var input = search.Box;
        var value = playlist ? row.Playlist ?? "" : row.Input;
        search.SetText(value);
        Watch(input, value, text =>
        {
            row.Input = playlist ? "" : text;
            row.Playlist = null;
        });
        var request = 0;
        void Suggest()
        {
            var version = ++request;
            actions.Run(async () =>
            {
                var choices = await actions.Smart.ChoicesAsync(row.Field, input.Text ?? "");
                if (request != version) return;
                options.Children.Clear();
                foreach (var choice in choices)
                    options.Children.Add(Ui.Button(choice.Name, () =>
                    {
                        if (playlist)
                        {
                            dirty = true;
                            row.Input = choice.Id.ToString(CultureInfo.InvariantCulture);
                            row.Playlist = choice.Name;
                            Render();
                        }
                        else input.Text = choice.Name;
                    }, "chip"));
            });
        }
        input.TextChanged += (_, _) => Suggest();
        search.Submitted += Suggest;
        panel.Children.Add(search);
        panel.Children.Add(options);
        Suggest();
    }
}
