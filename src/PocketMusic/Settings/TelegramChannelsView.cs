using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PocketMusic.Core.Sources.Telegram;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Shell;
using PocketMusic.Texts;

namespace PocketMusic.Settings;

/// <summary>
/// What «Мои каналы» shows.
/// </summary>
public enum TelegramChannelsState
{
    /// <summary>
    /// The list is loading.
    /// </summary>
    Loading,

    /// <summary>
    /// The channels of the account.
    /// </summary>
    Ready,

    /// <summary>
    /// «Нет каналов».
    /// </summary>
    Empty,

    /// <summary>
    /// «Не удалось загрузить каналы. Проверьте сеть».
    /// </summary>
    Failed,
}

/// <summary>
/// «Мои каналы»: the channels the account is subscribed to, with the selected ones on top; a selected channel that is gone is grey with
/// «Канал недоступен» and «Убрать из выбранных». The selection is kept when the list cannot be loaded.
/// </summary>
/// <param name="feed">
/// The feed, with its session.
/// </param>
/// <param name="clock">
/// The time of the skeletons.
/// </param>
/// <param name="navigator">
/// Opens the feed of a channel.
/// </param>
public sealed class TelegramChannelsViewModel(TelegramFeed feed, TimeProvider clock, INavigator? navigator = null) : ObservableObject
{
    private TelegramChannelsState _state = TelegramChannelsState.Loading;
    private bool _skeleton;
    private IReadOnlyList<TelegramChannel>? _channels;

    internal TelegramSession Session => feed.Session;

    internal TelegramChannelsState State
    {
        get => _state;
        private set => SetProperty(ref _state, value);
    }

    /// <summary>
    /// Whether the skeletons show: only when the list takes longer than 150 ms.
    /// </summary>
    internal bool ShowSkeleton
    {
        get => _skeleton;
        private set => SetProperty(ref _skeleton, value);
    }

    /// <summary>
    /// The channels of the account, or <see langword="null"/> before they are loaded.
    /// </summary>
    internal IReadOnlyList<TelegramChannel>? Channels
    {
        get => _channels;
        private set => SetProperty(ref _channels, value);
    }

    internal IReadOnlyList<TelegramChannel> Selected => feed.Session.Preferences.Channels;

    /// <summary>
    /// Whether a selected channel is still among the channels of the account; unknown channels count as available until the list loads.
    /// </summary>
    internal bool IsAvailable(TelegramChannel channel) => Channels is not { } known || known.Any(c => c.Id == channel.Id);

    internal bool IsSelected(TelegramChannel channel) => Selected.Any(c => c.Id == channel.Id);

    /// <summary>
    /// Loads the channels of the account.
    /// </summary>
    /// <param name="token">
    /// Cancels the load.
    /// </param>
    /// <returns>
    /// A task that completes when the state is known.
    /// </returns>
    internal async Task LoadAsync(CancellationToken token)
    {
        State = TelegramChannelsState.Loading;
        try
        {
            var channels = await new DelayedLoading(clock).RunAsync(feed.ChannelsAsync(token), show => ShowSkeleton = show, token);
            Channels = channels.OrderBy(c => c.Title, StringComparer.CurrentCultureIgnoreCase).ToList();
            State = Channels.Count == 0 && Selected.Count == 0 ? TelegramChannelsState.Empty : TelegramChannelsState.Ready;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (ex is TelegramException or Core.Metadata.Outbound.OutboundServiceDisabledException or IOException)
        {
            State = TelegramChannelsState.Failed;
        }
    }

    internal async Task ToggleAsync(TelegramChannel channel)
    {
        await feed.Session.SelectAsync(channel, !IsSelected(channel));
        OnPropertyChanged(nameof(Selected));
    }

    internal async Task DeselectAsync(TelegramChannel channel)
    {
        await feed.Session.SelectAsync(channel, false);
        OnPropertyChanged(nameof(Selected));
    }

    internal void Open(TelegramChannel channel) => navigator?.Open(new SettingsTelegramChannelRef(channel));
}

/// <summary>
/// The page «Мои каналы».
/// </summary>
public sealed class TelegramChannelsView : UserControl
{
    /// <summary>
    /// Builds the page.
    /// </summary>
    /// <param name="model">
    /// The model.
    /// </param>
    public TelegramChannelsView(TelegramChannelsViewModel model)
    {
        var lifetime = new CancellationTokenSource();
        var skeleton = new StackPanel { Name = "TelegramChannelsLoading", Spacing = 12 };
        for (var i = 0; i < 5; i++)
            skeleton.Children.Add(new Skeleton { Height = 40, HorizontalAlignment = HorizontalAlignment.Stretch });
        AutomationProperties.SetAccessibilityView(skeleton, AccessibilityView.Raw);
        var empty = new EmptyState(Icons.QueueMusic, TelegramTexts.NoChannelsTitle, TelegramTexts.NoChannelsText) { Name = "TelegramChannelsEmpty" };
        var failed = new EmptyState(Icons.CloudOff, TelegramTexts.ChannelsFailed, "", TelegramTexts.Retry,
            new RelayCommand(() => _ = model.LoadAsync(lifetime.Token))) { Name = "TelegramChannelsFailed" };
        var selected = new StackPanel { Name = "TelegramSelected", Spacing = 0 };
        var all = new StackPanel { Name = "TelegramAllChannels", Spacing = 0 };
        var selectedHeading = SettingsLayout.Heading(TelegramTexts.Selected, "Title2", 2);
        var allHeading = SettingsLayout.Heading(TelegramTexts.AllChannels, "Title2", 2);
        var allHint = SettingsLayout.Text(TelegramTexts.SelectHint, "Subhead");
        Content = SettingsLayout.Page(TelegramTexts.Channels, skeleton, failed, empty, selectedHeading, selected, allHeading, allHint, all);

        AttachedToVisualTree += (_, _) =>
        {
            if (lifetime.IsCancellationRequested)
            {
                lifetime.Dispose();
                lifetime = new();
            }
            model.PropertyChanged += Changed;
            Render();
            _ = model.LoadAsync(lifetime.Token);
        };
        DetachedFromVisualTree += (_, _) =>
        {
            model.PropertyChanged -= Changed;
            lifetime.Cancel();
        };
        Render();

        void Changed(object? sender, System.ComponentModel.PropertyChangedEventArgs args) => Dispatcher.UIThread.Post(Render);

        void Render()
        {
            var state = model.State;
            skeleton.IsVisible = state == TelegramChannelsState.Loading && model.ShowSkeleton;
            failed.IsVisible = state == TelegramChannelsState.Failed;
            empty.IsVisible = state == TelegramChannelsState.Empty;

            // The selected channels stay listed when the list fails: the choice is kept.
            selected.Children.Clear();
            foreach (var channel in model.Selected)
                selected.Children.Add(SelectedRow(channel));
            selectedHeading.IsVisible = selected.IsVisible = model.Selected.Count > 0 && state != TelegramChannelsState.Loading;

            all.Children.Clear();
            foreach (var channel in model.Channels ?? [])
            {
                var row = SettingsView.Toggle(channel.Title, () => _ = model.ToggleAsync(channel));
                row.Name = "TelegramChannel" + channel.Id.ToString(System.Globalization.CultureInfo.InvariantCulture);
                row.Description = channel.Username is { Length: > 0 } name ? "@" + name : TelegramTexts.PrivateChannel;
                row.IsOn = model.IsSelected(channel);
                all.Children.Add(row);
            }
            allHeading.IsVisible = allHint.IsVisible = all.IsVisible = state == TelegramChannelsState.Ready && all.Children.Count > 0;
        }

        Control SelectedRow(TelegramChannel channel)
        {
            var available = model.IsAvailable(channel);
            var row = new SettingsRow(channel.Title, activate: available ? () => model.Open(channel) : null)
            {
                Name = "TelegramSelected" + channel.Id.ToString(System.Globalization.CultureInfo.InvariantCulture),
                Description = available ? channel.Username is { Length: > 0 } name ? "@" + name : TelegramTexts.PrivateChannel
                    : TelegramTexts.ChannelUnavailable,
            };
            if (!available)
            {
                // Grey, with the reason in words, and the only action left: «Убрать из выбранных».
                row.Opacity = 0.6;
                var remove = SettingsLayout.TextAction(TelegramTexts.Deselect, () => _ = model.DeselectAsync(channel));
                remove.Name = "TelegramDeselect";
                row.SetAction(remove);
            }
            return row;
        }
    }
}
