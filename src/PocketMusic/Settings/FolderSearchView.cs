using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.VisualTree;
using PocketMusic.Core.Platform;
using PocketMusic.Shell;
using PocketMusic.ViewModels;
using PocketMusic.Views;

namespace PocketMusic.Settings;

/// <summary>
/// Pairs the reusable folder search with the permission gate shown in its stack page.
/// </summary>
public sealed record FolderSearchViewModel(FolderStepViewModel Folders, AccessGateViewModel Gate, IStorageAccess Storage);

internal sealed class FolderSearchView : UserControl
{
    private readonly FolderSearchViewModel _model;
    private readonly Panel _gate;
    private readonly Panel _folders;

    internal FolderSearchView(FolderSearchViewModel model)
    {
        _model = model;
        _gate = new Panel { Children = { new AccessGateView { DataContext = model.Gate } } };
        _folders = new Panel { Children = { new FolderStepView { DataContext = model.Folders } } };
        Content = new Panel { Children = { _gate, _folders } };
        AttachedToVisualTree += (_, _) =>
        {
            _model.Storage.Changed += AccessChanged;
            _model.Folders.PropertyChanged += FolderChanged;
            Refresh();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            _model.Storage.Changed -= AccessChanged;
            _model.Folders.PropertyChanged -= FolderChanged;
            _model.Folders.HandleBack();
        };
    }

    private void AccessChanged(object? sender, EventArgs e) => UiThread.Run(() =>
    {
        if (this.IsAttachedToVisualTree()) Refresh();
    });

    private void Refresh()
    {
        var granted = _model.Storage.HasCollectionAccess && _model.Storage.IsMounted;
        _gate.IsVisible = !granted;
        _folders.IsVisible = granted;
        if (granted) _model.Folders.OpenRescan();
        else _model.Folders.HandleBack();
    }

    private void FolderChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(FolderStepViewModel.IsVisible) || _model.Folders.IsVisible || !_folders.IsVisible) return;
        if (this.FindAncestorOfType<ShellView>()?.DataContext is ShellViewModel shell)
            shell.Tabs.FirstOrDefault(tab => ReferenceEquals(tab.Stack.Top.ViewModel, _model))?.Stack.Pop();
    }
}
