using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using PocketMusic.Core.Text;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Resources;
using PocketMusic.Shell;
using PocketMusic.Texts;

namespace PocketMusic.Settings;

/// <summary>
/// The card with the size of the collection and the free space of the phone: on the root of the settings it opens the storage page,
/// on that page it shows the size in large type and the action that gives access to the files.
/// </summary>
internal sealed class StorageSummary : Border
{
    // An empty line keeps its height, so the card does not grow when the numbers arrive.
    private const string Pending = " ";

    private static readonly StyledProperty<double> FontScaleProperty = AvaloniaProperty.Register<StorageSummary, double>("FontScale", 1);

    private readonly SettingsViewModel _model;
    private readonly bool _large;
    private readonly ItemSurface? _surface;
    private readonly TextBlock _size;
    private readonly TextBlock _tracks = Secondary("Body");
    private readonly TextBlock _free = Secondary("Subhead");
    private readonly Grid _captions = new() { ColumnSpacing = 12 };
    private readonly Border _track;
    private readonly Grid _bar = new() { Height = 8 };
    private readonly Button? _access;
    private readonly Skeleton _skeleton = new() { Width = 120, Height = 14, MinHeight = 14, HorizontalAlignment = HorizontalAlignment.Left, IsHitTestVisible = false };

    /// <summary>
    /// Creates the card.
    /// </summary>
    /// <param name="model">
    /// The settings that know the usage.
    /// </param>
    /// <param name="open">
    /// Opens the storage page; without it the card is the large one of that page.
    /// </param>
    internal StorageSummary(SettingsViewModel model, Action? open = null)
    {
        _model = model;
        _large = open is null;
        Name = "StorageSummary";
        this.Role(BackgroundProperty, "Surface.Card");
        this.Role(CornerRadiusProperty, "Radius.Hero");
        ClipToBounds = true;
        this.Role(FontScaleProperty, "Font.Scale");
        AutomationProperties.SetName(_skeleton, Strings.SettingsLoading);
        // The default fill of a placeholder is the surface of the card itself.
        _skeleton.Role(BackgroundProperty, "Surface3");

        // The whole bar is the phone: the music, everything else on it, and the free space.
        _track = new Border { Name = "StorageBar", CornerRadius = new(4), ClipToBounds = true, Child = _bar };
        _track.Role(BackgroundProperty, "Surface3");
        var music = new Border { Name = "StorageBarMusic" };
        music.Role(BackgroundProperty, "Accent");
        var other = new Border { Name = "StorageBarOther" };
        other.Role(BackgroundProperty, "Surface.OnSheet");
        Grid.SetColumn(other, 1);
        _bar.Children.AddRange([music, other]);

        var body = new StackPanel { Spacing = 10 };
        if (_large)
        {
            _size = SettingsLayout.Text(Pending, "Display");
            body.Children.Add(new WrapPanel { ItemSpacing = 8, Children = { _size, _tracks } });
            _access = SettingsLayout.Button(Strings.SettingsGiveAccess, model.RequestAccess, "primary");
            _access.HorizontalAlignment = HorizontalAlignment.Left;
            body.Children.AddRange([_track, new Panel { Children = { _free, _skeleton } }, _access]);
            body.Margin = new Thickness(SettingsCard.Inset);
            Child = body;
        }
        else
        {
            _size = Secondary("Subhead");
            _tracks.IsVisible = false;
            var title = SettingsLayout.Text(Strings.Settings_PhoneMusic, "Headline");
            var chevron = new PmIcon { Text = Icons.ChevronRight, Margin = new Thickness(0, 0, -6, 0) };
            chevron.Role(TextBlock.ForegroundProperty, "Text.Secondary");
            var header = new Grid { ColumnDefinitions = new("*,Auto"), Children = { title, chevron } };
            Grid.SetColumn(chevron, 1);
            _captions.Children.AddRange([new Panel { Children = { _size, _skeleton } }, _free]);
            body.Children.AddRange([header, _track, _captions]);
            _surface = new ItemSurface(Strings.Settings_PhoneMusic, open)
            {
                Name = "StorageCard", Content = body, Padding = new Thickness(SettingsCard.Inset, 12, SettingsCard.Inset, 16),
                HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            };
            Child = _surface;
        }

        ArrangeCaptions();
        Update();
        ViewLifetime.Observe(this, model, property =>
        {
            if (property is null or nameof(SettingsViewModel.Usage) or nameof(SettingsViewModel.HasAccess) or nameof(SettingsViewModel.IsUsageLoading))
                Update();
        });
    }

    private void Update()
    {
        var access = _model.HasAccess;
        var usage = access && _model.Usage is { HasAccess: true } known ? known : null;
        var size = usage is null ? Pending : _large ? SettingsText.Size(usage.CollectionBytes) : SettingsText.Usage(usage.CollectionBytes, usage.TrackCount);
        _size.Text = access ? size : Strings.SettingsNoAccess;
        _size.Classes.Set("TextDisplay", _large && access);
        _size.Classes.Set("TextHeadline", _large && !access);
        _tracks.Text = usage is null ? null : Nouns.Track.Count(usage.TrackCount);
        _free.Text = usage is null ? Pending : Loc.Format(Strings.Settings_FreeSpace, SettingsText.Size(usage.FreeBytes));
        _skeleton.IsVisible = access && _model.IsUsageLoading;
        if (_access is not null)
            _access.IsVisible = !access;

        // The size of the volume may be unknown or not match the other numbers: then only the texts tell the usage.
        var other = usage is { TotalBytes: > 0, FreeBytes: >= 0, CollectionBytes: >= 0 }
            && usage.FreeBytes <= usage.TotalBytes && usage.CollectionBytes <= usage.TotalBytes - usage.FreeBytes
            ? usage.TotalBytes - usage.FreeBytes - usage.CollectionBytes : -1;
        _track.IsVisible = other >= 0;
        if (usage is not null && other >= 0)
        {
            _bar.ColumnDefinitions = [Share(usage.CollectionBytes), Share(other), Share(usage.FreeBytes)];
            _bar.Children[0].IsVisible = usage.CollectionBytes > 0;
        }

        if (_surface is not null)
            AutomationProperties.SetName(_surface, string.Join(", ",
                new[] { Strings.Settings_PhoneMusic, Strings.SettingsOpen, _size.Text, _free.Text }.Where(part => !string.IsNullOrWhiteSpace(part))));
    }

    private static ColumnDefinition Share(long bytes) => new(bytes, GridUnitType.Star);

    private void ArrangeCaptions()
    {
        var stacked = GetValue(FontScaleProperty) >= 1.5;
        _captions.ColumnDefinitions = new(stacked ? "*" : "*,Auto");
        _captions.RowDefinitions = new(stacked ? "Auto,Auto" : "Auto");
        Grid.SetColumn(_free, stacked || _large ? 0 : 1);
        Grid.SetRow(_free, stacked && !_large ? 1 : 0);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == FontScaleProperty)
            ArrangeCaptions();
    }

    private static TextBlock Secondary(string style)
    {
        var text = SettingsLayout.Text(Pending, style);
        text.Role(TextBlock.ForegroundProperty, "Text.Secondary");
        return text;
    }
}
