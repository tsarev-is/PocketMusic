using System.Globalization;
using System.Text.Json;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input.TextInput;
using Avalonia.Layout;
using CommunityToolkit.Mvvm.ComponentModel;
using PocketMusic.Core.Library.SmartPlaylists;
using PocketMusic.Core.Library.Ui;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Player;
using PocketMusic.Shell;
using PocketMusic.Texts;

namespace PocketMusic.Library;

internal sealed partial class SmartPreview(SmartPlaylistService service, TimeProvider time) : ObservableObject
{
    [ObservableProperty] private string summary = "";
    private int revision;

    internal void Cancel() => revision++;

    internal async Task UpdateAsync(SmartRules? rules)
    {
        var request = ++revision;
        if (rules is null)
        {
            Summary = "Проверьте значения";
            return;
        }
        await Task.Delay(TimeSpan.FromMilliseconds(300), time);
        if (request != revision) return;
        var total = await service.PreviewAsync(rules);
        if (request == revision)
            Summary = total.Count == 0 ? SmartPlaylistEditor.Empty : "Подходит " + total.Format(Section.Tracks);
    }
}

internal sealed class SmartPlaylistEditor
{
    internal const string Empty = "Пока ничего не подходит";

    private static readonly Dictionary<string, string> Fields = new()
    {
        ["genre"] = "Жанр", ["artist"] = "Исполнитель", ["album"] = "Альбом", ["year"] = "Год",
        ["added"] = "Дата добавления", ["last_played"] = "Последнее прослушивание", ["plays"] = "Число прослушиваний",
        ["favorite"] = "В любимом", ["format"] = "Формат", ["bitrate"] = "Битрейт, кбит/с",
        ["duration"] = "Длительность, с", ["bpm"] = "Темп, BPM", ["playlist"] = "В плейлисте",
    };
    private static readonly Dictionary<string, string> Labels = new()
    {
        ["is"] = "Совпадает", ["is_not"] = "Не совпадает", ["contains"] = "Содержит",
        ["between"] = "От и до", ["gte"] = "От", ["lte"] = "До", ["within_days"] = "За последние дни",
        ["not_within_days"] = "Раньше или никогда", ["never"] = "Никогда", ["is_true"] = "Да", ["is_false"] = "Нет",
        ["none"] = "Без ограничения", ["tracks"] = "Треки", ["minutes"] = "Минуты", ["mb"] = "Мегабайты",
        ["random"] = "Случайные", ["most_played"] = "Чаще слушаемые", ["least_played"] = "Реже слушаемые",
        ["recently_added"] = "Недавно добавленные", ["least_recent_played"] = "Давно не слушанные",
        ["all"] = "Все правила", ["any"] = "Любое правило",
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
    private readonly StackPanel body = new() { Spacing = 12 };
    private readonly Button save;
    private readonly List<Draft> rows;
    private readonly string tempo;
    private bool templates;
    private string match;
    private string limit;
    private string amount;
    private string order;
    private SmartRules? current;

    private SmartPlaylistEditor(LibraryActions actions, ListRow? existing, SmartRules rules, int? coverage)
    {
        this.actions = actions;
        id = existing?.Id;
        preview = new(actions.Smart, actions.Time);
        name.Text = existing?.Title ?? "";
        name.Name = "SmartName";
        AutomationProperties.SetName(name, ShellTexts.PlaylistName);
        name.TextChanged += (_, _) => EnableSave();
        templates = existing is null;
        rows = rules.Rules.Select(r => new Draft(r)).ToList();
        match = rules.Match;
        limit = rules.Limit.Kind;
        amount = limit == "none" ? "50" : rules.Limit.Value.ToString(CultureInfo.InvariantCulture);
        order = rules.Limit.Order;
        tempo = coverage is > 0 ? $"Темп известен у {coverage} % коллекции" : "Нет данных о темпе";
        save = Ui.Button(ShellTexts.Save, Save, "primary");
        save.HorizontalAlignment = HorizontalAlignment.Stretch;
    }

    internal static async Task OpenAsync(LibraryActions actions, ListRow? existing = null)
    {
        if (actions.Sheets is not { } host) return;
        var rules = existing is null ? new SmartRules("all", [SmartRule.Number("added", "within_days", 30)], new())
            : await actions.Smart.ReadAsync(existing.Id);
        if (rules is null) { actions.Notice("Не удалось прочитать правила"); return; }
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
        var sheet = new BottomSheet(PlayerSheets.Header(id is null ? "Умный плейлист" : "Изменить правила"), body, footer)
        {
            FullHeight = true, VerticalAlignment = VerticalAlignment.Stretch, Name = "SmartEditor",
        };
        sheet.DetachedFromVisualTree += (_, _) => preview.Cancel();
        Render();
        host.Show(sheet);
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
        Dictionary<string, string>? labels = null)
    {
        labels ??= Labels;
        var menu = new StackPanel { IsVisible = false };
        var toggle = Row(title + " · " + labels[selected], () =>
        {
            if (menu.Children.Count == 0)
                foreach (var option in options)
                    menu.Children.Add(Row(labels[option], () => { choose(option); Render(); }));
            menu.IsVisible = !menu.IsVisible;
        });
        return new StackPanel { Children = { toggle, menu } };
    }

    private void Render()
    {
        body.Children.Clear();
        body.Children.Add(name);
        if (templates)
        {
            body.Children.Add(Ui.Paragraph("Шаблоны", "Headline"));
            void Template(string title, params SmartRule[] rules) => body.Children.Add(Row(title, () =>
            {
                if (string.IsNullOrWhiteSpace(name.Text)) name.Text = title;
                templates = false;
                match = "all";
                rows.Clear();
                rows.AddRange(rules.Select(r => new Draft(r)));
                Render();
            }));
            Template("Добавлено за 30 дней", SmartRule.Number("added", "within_days", 30));
            Template("Любимое, которое давно не звучало", new SmartRule("favorite", "is_true"), SmartRule.Number("last_played", "not_within_days", 30));
            Template("Ни разу не слушал", new SmartRule("last_played", "never"));
            Template("Быстрое: от 120 BPM", SmartRule.Number("bpm", "gte", 120));
        }
        body.Children.Add(Choice("Подходят", match, ["all", "any"], v => match = v));
        for (var i = 0; i < rows.Count; i++) AddRule(rows[i], i + 1);
        if (rows.Count < 100)
            body.Children.Add(Row("Добавить правило", () => { rows.Add(new(new("favorite", "is_true"))); Render(); }));
        body.Children.Add(Choice("Ограничить", limit, ["none", "tracks", "minutes", "mb"], v => limit = v));
        if (limit != "none") body.Children.Add(Input(Labels[limit], amount, v => amount = v));
        body.Children.Add(Choice("Порядок", order, ["random", "most_played", "least_played", "recently_added", "least_recent_played"], v => order = v));
        Changed();
    }

    private void AddRule(Draft row, int index)
    {
        var label = $"Правило {index}";
        var field = Fields[row.Field];
        var panel = new StackPanel { Spacing = 6 };
        panel.Children.Add(Choice(label, row.Field, Fields.Keys, v =>
        {
            if (row.Field == v) return;
            row.Field = v;
            row.Op = SmartRule.Operations(v)[0];
            row.Input = row.Upper = "";
            row.Playlist = null;
        }, Fields));
        var operations = Labels;
        if (row.Field == "added")
            operations = new(Labels) { ["not_within_days"] = "Раньше" };
        panel.Children.Add(Choice(label + " · Условие", row.Op, SmartRule.Operations(row.Field), v => row.Op = v, operations));
        if (row.Field == "bpm") panel.Children.Add(Ui.Paragraph(tempo, "Subhead"));
        if (row.Field is "genre" or "artist" or "album" or "playlist" or "format")
            AddLookup(panel, row, label + " · " + field);
        else if (row.Op is not ("never" or "is_true" or "is_false"))
        {
            var unit = row.Field is "added" or "last_played" ? "Дней" : field;
            var lower = row.Op == "between" ? "От" : operations[row.Op];
            if (unit == "Дней") panel.Children.Add(Ui.Paragraph(unit, "Subhead"));
            if (row.Op == "between") panel.Children.Add(Ui.Paragraph(lower, "Subhead"));
            panel.Children.Add(Input($"{label} · {unit} · {lower}", row.Input, v => row.Input = v));
            if (row.Op == "between")
            {
                panel.Children.Add(Ui.Paragraph("До", "Subhead"));
                panel.Children.Add(Input($"{label} · {unit} · До", row.Upper, v => row.Upper = v));
            }
        }
        if (rows.Count > 1)
            panel.Children.Add(Row($"Удалить правило {index}", () => { rows.Remove(row); Render(); }));
        body.Children.Add(panel);
    }

    private TextBox Input(string title, string value, Action<string> write, bool digits = true)
    {
        var box = new TextBox { Text = value, PlaceholderText = title };
        if (digits) TextInputOptions.SetContentType(box, TextInputContentType.Digits);
        AutomationProperties.SetName(box, title);
        box.TextChanged += (_, _) =>
        {
            var text = box.Text ?? "";
            if (text == value) return;
            value = text;
            write(text);
            Changed();
        };
        return box;
    }

    private void AddLookup(StackPanel panel, Draft row, string label)
    {
        var playlist = row.Field == "playlist";
        var options = new WrapPanel();
        var input = Input(label, playlist ? row.Playlist ?? "" : row.Input, text =>
        {
            row.Input = playlist ? "" : text;
            row.Playlist = null;
        }, false);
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
                            row.Input = choice.Id.ToString(CultureInfo.InvariantCulture);
                            row.Playlist = choice.Name;
                            Render();
                        }
                        else input.Text = choice.Name;
                    }, "chip"));
            });
        }
        input.TextChanged += (_, _) => Suggest();
        panel.Children.Add(input);
        panel.Children.Add(options);
        Suggest();
    }
}
