using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Platform.Storage;
using PocketMusic.Core.Presentation;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Resources;

namespace PocketMusic.Shell;

/// <summary>
/// Takes files and folders that are dropped on the window of a computer into the library, and says so while they are over it.
/// </summary>
internal sealed class MusicDrop : Border
{
    private readonly Func<ShellViewModel?> _shell;

    /// <summary>
    /// Creates the layer; it lies over the pages and lets the pointer through.
    /// </summary>
    /// <param name="area">
    /// Where files can be dropped.
    /// </param>
    /// <param name="shell">
    /// The shell in use.
    /// </param>
    internal MusicDrop(Control area, Func<ShellViewModel?> shell)
    {
        _shell = shell;
        Name = "MusicDrop";
        IsVisible = false;
        IsHitTestVisible = false;
        Margin = new Thickness(12);
        CornerRadius = new CornerRadius(16);
        BorderThickness = new Thickness(2);
        this.Role(BorderBrushProperty, "Accent");
        var ground = new Border { Opacity = .92, CornerRadius = new CornerRadius(14) };
        ground.Role(BackgroundProperty, "Bg.Base");
        var icon = new PmIcon { Text = Icons.LibraryMusic, FontSize = 48, HorizontalAlignment = HorizontalAlignment.Center };
        icon.Role(TextBlock.ForegroundProperty, "Accent");
        var text = Ui.Text(Strings.Import_DropHere, "Title3", 2);
        text.HorizontalAlignment = HorizontalAlignment.Center;
        Child = new Panel
        {
            Children = { ground, new StackPanel { Spacing = 12, VerticalAlignment = VerticalAlignment.Center, Children = { icon, text } } },
        };
        if (HostFeatures.Current.IsPhone)
            return;
        DragDrop.SetAllowDrop(area, true);
        area.AddHandler(DragDrop.DragEnterEvent, OnOver);
        area.AddHandler(DragDrop.DragOverEvent, OnOver);
        area.AddHandler(DragDrop.DragLeaveEvent, (_, _) => IsVisible = false);
        area.AddHandler(DragDrop.DropEvent, OnDrop);
    }

    private bool Takes(DragEventArgs e) =>
        _shell() is { ImportEntry: not null, IsTabContentGated: false } && e.DataTransfer.Contains(DataFormat.File);

    private void OnOver(object? sender, DragEventArgs e)
    {
        IsVisible = Takes(e);
        e.DragEffects = IsVisible ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void OnDrop(object? sender, DragEventArgs e)
    {
        IsVisible = false;
        e.Handled = true;
        if (!Takes(e))
            return;
        var paths = (e.DataTransfer.TryGetFiles() ?? []).Select(file => file.TryGetLocalPath()).OfType<string>().ToList();
        if (paths.Count > 0)
            _ = _shell()!.ImportEntry!.AddAsync(paths);
    }
}
