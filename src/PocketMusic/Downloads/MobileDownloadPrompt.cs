using Avalonia.Automation;
using Avalonia.Controls;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Platform;
using PocketMusic.DesignSystem;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Resources;
using PocketMusic.Shell;
using PocketMusic.ViewModels;

namespace PocketMusic.Downloads;

/// <summary>
/// Asks at once what to do with a download that «Только по Wi-Fi» holds on a mobile network: without the question it looks started and
/// the reason is seen only in «Загрузки».
/// </summary>
public sealed class MobileDownloadPrompt : IDisposable
{
    private readonly DownloadCoordinator _downloads;
    private readonly SheetPresenter _sheets;
    private readonly SnackbarQueue _messages;
    private readonly AppPresence _presence;
    private readonly INetworkStatus _network;
    private readonly ILogger<MobileDownloadPrompt> _logger;
    // The downloads the open question is about; every question has a set of its own.
    private HashSet<long> _asked = [];
    private BottomSheet? _sheet;
    private SheetHost? _host;
    private bool _waits;

    /// <summary>
    /// Listens to the downloads of the owner.
    /// </summary>
    /// <param name="downloads">
    /// The downloads.
    /// </param>
    /// <param name="sheets">
    /// Where the question opens.
    /// </param>
    /// <param name="messages">
    /// The short messages.
    /// </param>
    /// <param name="presence">
    /// Whether the app is on the screen: otherwise there is nobody to ask.
    /// </param>
    /// <param name="network">
    /// The network: the answer «Подождать Wi-Fi» holds until it is unmetered.
    /// </param>
    /// <param name="logger">
    /// Log.
    /// </param>
    public MobileDownloadPrompt(DownloadCoordinator downloads, SheetPresenter sheets, SnackbarQueue messages, AppPresence presence,
        INetworkStatus network, ILogger<MobileDownloadPrompt> logger)
    {
        (_downloads, _sheets, _messages, _presence, _network, _logger) = (downloads, sheets, messages, presence, network, logger);
        _downloads.HeldForWifi += OnHeld;
        _network.Changed += OnNetwork;
    }

    /// <summary>
    /// Asks about a download the owner has touched again while it waits.
    /// </summary>
    /// <param name="id">
    /// The root job.
    /// </param>
    /// <returns>
    /// A task that completes when the question is on the screen, or when the download waits no more.
    /// </returns>
    public async Task AskAsync(long id)
    {
        if (await _downloads.IsHeldForWifiAsync(id).ConfigureAwait(true))
        {
            Show(id);
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _downloads.HeldForWifi -= OnHeld;
        _network.Changed -= OnNetwork;
    }

    private void OnHeld(long id) => UiThread.Run(() =>
    {
        if (!_presence.IsVisible)
        {
            return;
        }

        // The owner has already chosen to wait on this mobile network: the next downloads say it in a line and do not ask again.
        if (_waits)
        {
            _messages.Show(new(Strings.Downloads_ReasonWifiRequired, ActionLabel: Strings.Downloads_MobileNow, Action: () => Allow([id])));
            return;
        }

        Show(id);
    });

    private void OnNetwork(object? sender, EventArgs e)
    {
        if (_network.IsUnmetered)
        {
            UiThread.Run(() =>
            {
                _waits = false;
                // The downloads run by themselves now: there is nothing left to ask.
                if (_sheet is { } open && _sheets.Host is { } host && ReferenceEquals(host.Current, open))
                {
                    host.TryCloseTop();
                }
            });
        }
    }

    private void Show(long id)
    {
        if (_sheets.Host is not { } host)
        {
            return;
        }

        // An activity made anew has sheets of its own; the question of the old one went away without an answer, and the next answer is
        // not about its downloads.
        if (_host != host)
        {
            _host = host;
            _sheet = null;
            _asked = [];
        }

        var asked = _asked;
        asked.Add(id);
        if (_sheet is not null)
        {
            return;
        }

        var heading = Ui.Text(Strings.Downloads_MobileTitle, "Title2", 3);
        AutomationProperties.SetHeadingLevel(heading, 1);
        var text = Ui.Paragraph(Strings.Downloads_MobileText, "Body");
        text.Role(TextBlock.ForegroundProperty, "Text.Secondary");
        var now = Choice("MobileDownloadNow", Strings.Downloads_MobileNow, "primary", () => Allow([.. asked]));
        var wait = Choice("MobileDownloadWait", Strings.Downloads_MobileWait, "secondary", () => _waits = true);
        var always = Choice("MobileDownloadAlways", Strings.Downloads_MobileAlways, "text", () => Run(() => _downloads.SetWifiOnlyAsync(false)));
        var sheet = new BottomSheet(heading, new StackPanel { Spacing = 8, Children = { text, now, wait, always } }) { Name = "MobileDownloadSheet" };

        void Closed(BottomSheet closed)
        {
            if (ReferenceEquals(closed, sheet))
            {
                host.Closed -= Closed;
                if (ReferenceEquals(_sheet, sheet))
                {
                    _sheet = null;
                    _asked = [];
                }
            }
        }

        _sheet = sheet;
        host.Closed += Closed;
        host.Show(sheet);

        Button Choice(string name, string label, string style, Action act)
        {
            var button = Ui.Button(label, () =>
            {
                act();
                if (ReferenceEquals(host.Current, _sheet))
                {
                    host.TryCloseTop();
                }
            }, style);
            button.Name = name;
            button.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch;
            AutomationProperties.SetName(button, label);
            return button;
        }
    }

    private void Allow(IReadOnlyList<long> ids) => Run(async () =>
    {
        foreach (var id in ids)
        {
            await _downloads.AllowMobileAsync(id).ConfigureAwait(true);
        }
    });

    private async void Run(Func<Task> work)
    {
        try
        {
            await work().ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogWarning(exception, "The downloads could not be moved to the mobile network.");
            _messages.Show(new(Strings.LibActionFailed));
        }
    }
}
