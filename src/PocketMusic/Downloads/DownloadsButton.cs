using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Shell;
using PocketMusic.Texts;

namespace PocketMusic.Downloads;

/// <summary>
/// The way to «Загрузки»: the icon, and over its corner the number of downloads that wait for the owner. What runs by itself leaves
/// the button as it is.
/// </summary>
public sealed class DownloadsButton : Panel
{
    private readonly DownloadsViewModel _model;
    private readonly TextBlock _count = new()
    {
        FontSize = 10,
        FontWeight = FontWeight.SemiBold,
        HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center,
    };

    private readonly Border _badge;

    /// <summary>
    /// Creates the button.
    /// </summary>
    /// <param name="model">
    /// The downloads.
    /// </param>
    /// <param name="navigator">
    /// Opens the page.
    /// </param>
    public DownloadsButton(DownloadsViewModel model, INavigator navigator)
    {
        _model = model;
        Button = Ui.IconButton(Icons.Download, DownloadTexts.Downloads, () => navigator.Open(new DownloadsRef()));
        Button.Name = "DownloadsButton";
        _count.Role(TextBlock.ForegroundProperty, "Bg.Base");

        // Kept inside the touch target, so the number comes and goes without moving the neighbors.
        _badge = new Border
        {
            Name = "DownloadsBadge",
            MinWidth = 16,
            Height = 16,
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(4, 0),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 6, 4, 0),
            IsHitTestVisible = false,
            Child = _count,
        };
        _badge.Role(Border.BackgroundProperty, "Accent");
        // The number is part of the name of the button, not a separate element.
        AutomationProperties.SetAccessibilityView(_badge, AccessibilityView.Raw);
        Children.AddRange([Button, _badge]);
        Update();
        ViewLifetime.Observe(this, model, property =>
        {
            if (property is null or nameof(DownloadsViewModel.AttentionCount))
            {
                Update();
            }
        });
    }

    /// <summary>
    /// Gets the touch target.
    /// </summary>
    public Button Button { get; }

    private void Update()
    {
        var count = _model.AttentionCount;
        _badge.IsVisible = count > 0;
        _count.Text = count > 99 ? "99+" : count.ToString(CultureInfo.InvariantCulture);
        AutomationProperties.SetName(Button, DownloadTexts.ButtonName(count));
    }
}
