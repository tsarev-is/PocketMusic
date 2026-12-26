using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Resources;
using PocketMusic.Texts;

namespace PocketMusic.NetworkTracks;

/// <summary>
/// «Не рекомендовать такое» beside «Скачать» of a track the app suggests. The press skips the track that plays, so the button takes care that
/// it never answers about the next one: neither when the track changes under the finger nor by the second press of a double click.
/// </summary>
internal sealed class DislikeButton : Button
{
    private const long DoublePress = 1000;

    private readonly PmIcon _icon = new() { Text = Icons.ThumbDown };
    private long _track;
    private long? _held;
    private (long Track, long At)? _last;

    /// <summary>
    /// Creates the button.
    /// </summary>
    internal DislikeButton()
    {
        Name = "NetworkDislike";
        Classes.Add("icon");
        MinWidth = MinHeight = 48;
        Content = _icon;
        AddHandler(PointerPressedEvent, (_, _) => _held = _track, RoutingStrategies.Tunnel);
        // A press let go beside the button answers nothing, and must not hold back the next one.
        PointerCaptureLost += (_, _) => _held = null;
        Click += (_, _) =>
        {
            var held = _held ?? _track;
            _held = null;
            var now = Environment.TickCount64;
            if (held != _track || _last is { } last && last.Track != _track && now - last.At < DoublePress)
                return;
            _last = (_track, now);
            Disliked?.Invoke(_track);
        };
    }

    /// <inheritdoc />
    protected override Type StyleKeyOverride => typeof(Button);

    /// <summary>
    /// The owner answered about this track.
    /// </summary>
    internal event Action<long>? Disliked;

    /// <summary>
    /// Shows the answer to a track.
    /// </summary>
    /// <param name="track">
    /// The track.
    /// </param>
    /// <param name="on">
    /// Whether the app must not recommend it. The same press then takes the answer back.
    /// </param>
    /// <param name="title">
    /// The title of the track, for the screen reader.
    /// </param>
    internal void Show(long track, bool on, string title)
    {
        _track = track;
        _icon.IsFilled = on;
        _icon.ShowOn(on);
        var name = RecommendationTexts.LessLike + ": " + title;
        AutomationProperties.SetName(this, on ? string.Format(Strings.ActionState, name, Strings.Selected) : name);
        if (!HostFeatures.Current.IsPhone)
            ToolTip.SetTip(this, RecommendationTexts.LessLike);
    }
}
