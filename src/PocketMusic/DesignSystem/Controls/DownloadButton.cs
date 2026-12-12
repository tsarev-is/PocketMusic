using Avalonia.Automation;
using Avalonia.Controls;
using PocketMusic.Resources;
using PocketMusic.Texts;

namespace PocketMusic.DesignSystem.Controls;

/// <summary>
/// What a download button shows.
/// </summary>
public enum DownloadButtonState
{
    /// <summary>
    /// «Скачать».
    /// </summary>
    Download,

    /// <summary>
    /// The job waits or prepares: an indeterminate ring.
    /// </summary>
    Waiting,

    /// <summary>
    /// The job downloads: a ring with progress.
    /// </summary>
    Progress,

    /// <summary>
    /// The job needs the choice of a copy: «?».
    /// </summary>
    Choice,

    /// <summary>
    /// The track was downloaded: a check mark.
    /// </summary>
    Done,

    /// <summary>
    /// The track is in the collection: «Играть».
    /// </summary>
    Play,
}

/// <summary>
/// The button at the end of a found track: download, the ring of its progress, the check, «?» for the choice of a copy and «Играть»
/// once the track is in the collection.
/// </summary>
public sealed class DownloadButton : Button
{
    private readonly PmIcon _icon = new() { Text = Icons.Download };
    private readonly ProgressIndicator _ring = new(ring: true);
    private readonly TextBlock _question = Ui.Text("?", "Headline");
    private DownloadButtonState _state;
    private string _title = "";

    /// <summary>
    /// Creates the button in the state «Скачать».
    /// </summary>
    public DownloadButton()
    {
        Name = "DownloadButton";
        Classes.Add("icon");
        MinWidth = 48;
        MinHeight = 48;
        Apply();
    }

    /// <inheritdoc />
    protected override Type StyleKeyOverride => typeof(Button);

    /// <summary>
    /// Gets the state.
    /// </summary>
    public DownloadButtonState State => _state;

    /// <summary>
    /// Sets the state.
    /// </summary>
    /// <param name="state">
    /// The state.
    /// </param>
    /// <param name="progress">
    /// The share from 0 to 1 for <see cref="DownloadButtonState.Progress"/>.
    /// </param>
    /// <param name="title">
    /// The title of the track, for the accessible name.
    /// </param>
    public void Show(DownloadButtonState state, double? progress, string title)
    {
        _state = state;
        _title = title;
        if (state is DownloadButtonState.Waiting or DownloadButtonState.Progress)
            _ring.Report(Strings.Downloads_ButtonDownloading, (long)((progress ?? 0) * 1000), state == DownloadButtonState.Progress && progress is not null ? 1000 : null);
        Apply();
    }

    private void Apply()
    {
        (Content, var name) = _state switch
        {
            DownloadButtonState.Waiting or DownloadButtonState.Progress => ((object)_ring, Loc.Format(Strings.Downloads_ButtonDownloadingName, _title)),
            DownloadButtonState.Choice => (_question, Loc.Format(Strings.Downloads_ButtonChoiceName, _title)),
            DownloadButtonState.Done => (SetIcon(Icons.DownloadDone), Loc.Format(Strings.Downloads_ButtonDoneName, _title)),
            DownloadButtonState.Play => (SetIcon(Icons.PlayArrow), Loc.Format(Strings.Downloads_ButtonPlayName, _title)),
            _ => (SetIcon(Icons.Download), Loc.Format(Strings.Downloads_ButtonDownloadName, _title)),
        };
        AutomationProperties.SetName(this, name);
    }

    private PmIcon SetIcon(string glyph)
    {
        _icon.Text = glyph;
        return _icon;
    }
}
