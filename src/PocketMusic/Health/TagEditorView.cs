using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.VisualTree;
using PocketMusic.DesignSystem;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Settings;
using PocketMusic.Shell;
using PocketMusic.Texts;

namespace PocketMusic.Health;

/// <summary>
/// The editor of tags: a field per tag with its hint below, «Сохранить» fixed at the bottom so that it is visible at any font size, and
/// «Не сохранять изменения?» when «назад» would drop an edit.
/// </summary>
public sealed class TagEditorView : UserControl
{
    private readonly TagEditorViewModel _model;
    private readonly StackPanel _fields = new() { Spacing = 12, Margin = new Thickness(16, 8, 16, 16) };
    private readonly Dictionary<TagField, (TextBox Box, TextBlock Hint)> _inputs = [];
    private readonly Button _save;
    private readonly TextBlock _libraryOnly = SettingsLayout.Text(HealthTexts.LibraryOnly, "Subhead");
    private readonly TextBlock _cover = SettingsLayout.Text(string.Empty, "Subhead");
    private IDisposable? _mode;
    private bool _built;
    private bool _attempted;

    /// <summary>
    /// Creates the editor.
    /// </summary>
    /// <param name="model">
    /// The editor.
    /// </param>
    public TagEditorView(TagEditorViewModel model)
    {
        _model = model;
        Name = "TagEditor";
        _save = SettingsLayout.Button(HealthTexts.Save, Save, "secondary");
        _save.Name = "TagEditorSave";
        _save.HorizontalAlignment = HorizontalAlignment.Stretch;
        _save.Margin = new Thickness(16, 8);
        _libraryOnly.Name = "TagEditorLibraryOnly";
        DockPanel.SetDock(_save, Dock.Bottom);
        var body = new DockPanel { Children = { _save, new ScrollViewer { Content = _fields } } };
        Content = SettingsLayout.PageWithContent(model.IsAlbum ? HealthTexts.AlbumTags : HealthTexts.TrackTags, WideLayout.Center(body), isColumn: true);
        Build();
        AttachedToVisualTree += (_, _) =>
        {
            _model.PropertyChanged += ModelChanged;
            _model.Closed += Close;
            Build();
            Update(syncText: true);
        };
        DetachedFromVisualTree += (_, _) =>
        {
            _model.PropertyChanged -= ModelChanged;
            _model.Closed -= Close;
            _mode?.Dispose();
            _mode = null;
        };
    }

    /// <summary>
    /// «назад» while the edit has changes: asks «Не сохранять изменения?».
    /// </summary>
    internal void ConfirmLeave()
    {
        // The back press used the mode up. It is taken again at once: whatever closes the question (a swipe, a touch outside, another
        // «назад»), the next «назад» asks again; only «Не сохранять» drops the edit.
        _mode = null;
        Update(syncText: false);
        if (this.FindAncestorOfType<SheetHost>() is not { } host)
        {
            return;
        }

        var discard = SettingsLayout.Button(HealthTexts.Discard, () =>
        {
            if (host.TryCloseTop())
            {
                _mode?.Dispose();
                _mode = null;
                _model.Discard();
            }
        }, "secondary");
        discard.Name = "TagEditorDiscard";
        var keep = SettingsLayout.Button(HealthTexts.KeepEditing, () =>
        {
            host.TryCloseTop();
            Update(syncText: false);
        });
        keep.Name = "TagEditorKeep";
        host.Show(new BottomSheet(SettingsLayout.Heading(HealthTexts.DiscardQuestion), new StackPanel(), new StackPanel { Children = { discard, keep } }));
    }

    private void ModelChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(TagEditorViewModel.Loaded) or "" && !_built)
        {
            Build();
        }

        // Only a full refresh (opening, «Не сохранять») puts the values of the model into the boxes: while the owner types, a box is the source.
        Update(syncText: string.IsNullOrEmpty(e.PropertyName));
    }

    private void Build()
    {
        if (!_model.Loaded)
        {
            if (_model.Failed && _fields.Children.Count == 0)
            {
                _fields.Children.Add(SettingsLayout.ReadError(_model.ReloadAsync));
            }

            return;
        }

        if (_built)
        {
            return;
        }

        _built = true;
        _fields.Children.Clear();
        if (_model.LibraryOnly)
        {
            _fields.Children.Add(_libraryOnly);
        }

        foreach (var field in _model.Fields)
        {
            var label = SettingsLayout.Text(Label(field), "Subhead");
            var box = new TextBox { Text = _model.Value(field), Name = "TagField" + field };
            AutomationProperties.SetName(box, Label(field));
            AutomationProperties.SetLabeledBy(box, label);
            if (_inputs.Count == 0) box.FocusOnOpen();
            box.SubmitWith(_save, Save);
            var hint = SettingsLayout.Text(string.Empty, "Subhead");
            hint.Name = "TagHint" + field;
            hint.Role(TextBlock.ForegroundProperty, "State.Error");
            hint.IsVisible = false;
            box.TextChanging += (_, _) => _model.SetValue(field, box.Text);
            _inputs[field] = (box, hint);
            _fields.Children.Add(new StackPanel { Spacing = 4, Children = { label, box, hint } });
        }

        if (_model.IsAlbum)
        {
            var pick = SettingsLayout.Button(HealthTexts.PickCover, () => _ = _model.PickCoverAsync());
            pick.Name = "TagEditorPickCover";
            _cover.Name = "TagEditorCover";
            _fields.Children.Add(new StackPanel
            {
                Spacing = 4,
                Children = { SettingsLayout.Text(HealthTexts.FieldCover, "Subhead"), _cover, pick },
            });
        }
    }

    private void Save()
    {
        if (_model.Saving) return;
        if (_model.CanSave)
        {
            _ = _model.SaveAsync();
            return;
        }
        _attempted = true;
        Update(syncText: false);
        _inputs.Values.FirstOrDefault(input => input.Hint.IsVisible).Box?.Focus();
    }

    private void Update(bool syncText)
    {
        foreach (var (field, (box, hint)) in _inputs)
        {
            if (syncText && box.Text != _model.Value(field))
            {
                box.Text = _model.Value(field);
            }

            var error = _attempted ? _model.Error(field) : null;
            hint.Text = error;
            hint.IsVisible = error is not null;
            box.Error(error);
        }

        _cover.Text = _model.CoverChosen ? HealthTexts.CoverChosen : string.Empty;
        _cover.IsVisible = _model.CoverChosen;
        _save.IsVisible = !_model.Failed;
        _save.IsEnabled = _model.CanSave || (!_attempted && _model.HasChanges && !_model.Saving);
        var label = _model.Saving ? HealthTexts.Saving : HealthTexts.Save;
        if (_save.Content is TextBlock text)
        {
            text.Text = label;
        }

        AutomationProperties.SetName(_save, label);

        // While the files are written there is nothing left to drop: «назад» leaves the page, and the save ends with its snackbar.
        var asks = _model.HasChanges && !_model.Saving;
        var shell = this.FindAncestorOfType<ShellView>()?.DataContext as ShellViewModel;
        if (asks && _mode is null && shell is not null)
        {
            _mode = shell.Modes.Enter(ConfirmLeave);
        }
        else if (!asks && _mode is not null)
        {
            _mode.Dispose();
            _mode = null;
        }
    }

    private void Close()
    {
        _mode?.Dispose();
        _mode = null;
        if (this.FindAncestorOfType<ShellView>()?.DataContext is ShellViewModel shell)
        {
            var tab = shell.Tabs.FirstOrDefault(tab => ReferenceEquals(tab.Stack.Top.ViewModel, _model));
            if (tab is not null && tab.Stack.CanPop)
            {
                tab.Stack.Pop();
            }
        }
    }

    private static string Label(TagField field) => field switch
    {
        TagField.Title => HealthTexts.FieldTitle,
        TagField.Artist => HealthTexts.FieldArtist,
        TagField.Album => HealthTexts.FieldAlbum,
        TagField.AlbumArtist => HealthTexts.FieldAlbumArtist,
        TagField.Year => HealthTexts.FieldYear,
        TagField.TrackNumber => HealthTexts.FieldTrack,
        TagField.DiscNumber => HealthTexts.FieldDisc,
        _ => HealthTexts.FieldGenre,
    };
}
