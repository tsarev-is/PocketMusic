using CommunityToolkit.Mvvm.ComponentModel;

namespace PocketMusic.ViewModels;

/// <summary>
/// The main screen: the scan strip, what the library already holds, and the access screen over all.
/// </summary>
public sealed partial class MainViewModel : ObservableObject
{
    public MainViewModel(ScanStatusStripViewModel scanStatus, AccessGateViewModel accessGate, LibraryOverviewViewModel overview)
    {
        ScanStatus = scanStatus;
        AccessGate = accessGate;
        Overview = overview;
    }

    /// <summary>
    /// The app's name shown in the screen's header.
    /// </summary>
    public string Title => "PocketMusic";

    /// <summary>
    /// The scan strip.
    /// </summary>
    public ScanStatusStripViewModel ScanStatus { get; }

    /// <summary>
    /// The access screen.
    /// </summary>
    public AccessGateViewModel AccessGate { get; }

    /// <summary>
    /// What the library already holds.
    /// </summary>
    public LibraryOverviewViewModel Overview { get; }
}
