using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Platform;

namespace PocketMusic.Shell;

/// <summary>
/// Draws the shell from edge to edge and tells it the safe area and the keyboard height.
/// </summary>
/// <remarks>
/// The shell pads itself: Avalonia's automatic safe area padding is off, so the backgrounds reach the edges while the controls
/// stay clear of the cutout, the status bar and the navigation bar.
/// </remarks>
public sealed class InsetsHost
{
    private TopLevel? _top;
    private Thickness? _override;
    private double? _keyboardOverride;
    private Func<Thickness>? _source;

    /// <summary>
    /// Raised when the safe area or the keyboard changes.
    /// </summary>
    public event Action? Changed;

    /// <summary>
    /// Gets the area the system bars and the cutout take.
    /// </summary>
    /// <remarks>
    /// Avalonia converts the system insets with the scaling it knows at that moment and reports a change only when the system
    /// does: at startup the last report may come while the scaling is still 1, in pixels. The value is therefore read anew on
    /// every use, and the shell uses it again whenever the scaling or its size changes.
    /// </remarks>
    public Thickness SafeArea => _override ?? _source?.Invoke() ?? _top?.InsetsManager?.SafeAreaPadding ?? default;

    /// <summary>
    /// Gets the height the keyboard covers.
    /// </summary>
    public double Keyboard => _keyboardOverride ?? (_top?.InputPane is { State: InputPaneState.Open } pane
        ? KeyboardOverlap(_top.ClientSize.Height, pane.OccludedRect) : 0);

    // In edge-to-edge windows Android ends the pane rectangle above the navigation bar.
    // The part of the window below its top edge is unavailable to a bottom-aligned sheet.
    internal static double KeyboardOverlap(double windowHeight, Rect pane) =>
        pane.Height > 0 ? Math.Clamp(windowHeight - pane.Top, 0, windowHeight) : 0;

    /// <summary>
    /// Connects to a window.
    /// </summary>
    /// <param name="top">
    /// The window, or <see langword="null"/> to disconnect.
    /// </param>
    public void Attach(TopLevel? top)
    {
        if (_top?.InsetsManager is { } oldInsets)
        {
            oldInsets.SafeAreaChanged -= OnSafeAreaChanged;
        }

        if (_top?.InputPane is { } oldPane)
        {
            oldPane.StateChanged -= OnKeyboardChanged;
        }

        if (_top is not null)
        {
            _top.ScalingChanged -= OnScalingChanged;
        }

        _top = top;
        if (top is null)
        {
            return;
        }

        TopLevel.SetAutoSafeAreaPadding(top, false);
        top.ScalingChanged += OnScalingChanged;
        if (top.InsetsManager is { } insets)
        {
            insets.DisplayEdgeToEdgePreference = true;
            insets.SafeAreaChanged += OnSafeAreaChanged;
        }

        if (top.InputPane is { } pane)
        {
            pane.StateChanged += OnKeyboardChanged;
        }

        Changed?.Invoke();
    }

    /// <summary>
    /// Replaces the system values, for tests.
    /// </summary>
    /// <param name="safeArea">
    /// The safe area.
    /// </param>
    /// <param name="keyboard">
    /// The keyboard height.
    /// </param>
    public void Override(Thickness safeArea, double keyboard = 0)
    {
        _override = safeArea;
        _keyboardOverride = keyboard;
        Changed?.Invoke();
    }

    /// <summary>
    /// Replaces the system source of the safe area without a change notice, for tests: the platform may change the value without
    /// telling, as Avalonia does while the scaling settles.
    /// </summary>
    /// <param name="source">
    /// Reads the safe area.
    /// </param>
    internal void UseSource(Func<Thickness> source) => _source = source;

    private void OnSafeAreaChanged(object? sender, SafeAreaChangedArgs e) => Changed?.Invoke();

    private void OnScalingChanged(object? sender, EventArgs e) => Changed?.Invoke();

    private void OnKeyboardChanged(object? sender, InputPaneStateEventArgs e) => Changed?.Invoke();
}
