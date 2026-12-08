using CommunityToolkit.Mvvm.ComponentModel;

namespace PocketMusic.ViewModels;

/// <summary>
/// The main screen.
/// </summary>
public sealed partial class MainViewModel : ObservableObject
{
    /// <summary>
    /// The app's name shown in the screen's header.
    /// </summary>
    public string Title => "PocketMusic";
}
