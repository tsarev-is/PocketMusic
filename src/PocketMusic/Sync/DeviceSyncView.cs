using System.ComponentModel;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PocketMusic.Core.Settings;
using PocketMusic.Core.Sync;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Resources;
using PocketMusic.Settings;
using PocketMusic.Shell;
using PocketMusic.Texts;
using PocketMusic.ViewModels;

namespace PocketMusic.Sync;

/// <summary>
/// The page of the sync with another device.
/// </summary>
public sealed record DeviceSyncRef : NavRef;

/// <summary>
/// What the page of the sync works with.
/// </summary>
/// <param name="sync">
/// The sync.
/// </param>
/// <param name="scanner">
/// The camera of a phone.
/// </param>
/// <param name="settings">
/// Keeps what each device takes part in; without it there are no switches.
/// </param>
public sealed class DeviceSyncViewModel(DeviceSync sync, ISyncScanner? scanner = null, ISettingsStore? settings = null)
{
    internal ISettingsStore? Settings => settings;

    internal DeviceSync Sync => sync;

    /// <summary>
    /// What went wrong with the camera or with forgetting a device.
    /// </summary>
    internal string? Message { get; set; }

    internal async Task ScanAsync(Action render)
    {
        Message = null;
        var (end, text) = scanner is null ? (SyncScanEnd.Failed, null) : await scanner.ScanAsync();
        Message = end switch
        {
            SyncScanEnd.Denied => Strings.Sync_CameraDenied,
            SyncScanEnd.Failed => Strings.Sync_CameraFailed,
            _ => null,
        };
        if (end == SyncScanEnd.Read)
            _ = sync.PairAsync(text);
        else
            render();
    }
}

/// <summary>
/// The sync with another device: on the computer the code to be scanned, on the phone the buttons that start it, and on both what is going
/// on and how it ended. The computer lets a new phone in only while this page is open. Each paired device has its switches here.
/// </summary>
public sealed class DeviceSyncView : UserControl
{
    private readonly DeviceSyncViewModel _model;
    private readonly StackPanel _state = new() { Spacing = 12, Margin = new Thickness(SettingsCard.Inset, 12) };
    private readonly SettingsCard _devices = new();
    private readonly SettingsCard _removed = new() { Name = "SyncRemoved", IsVisible = false };
    private readonly ProgressIndicator _progress = new() { Name = "SyncProgress" };
    private readonly TextBlock _title = new() { TextTrimming = TextTrimming.CharacterEllipsis, MaxLines = 1 };
    private IReadOnlyList<SyncDevice>? _known = [];
    private object? _shown;
    private ShellViewModel? _shell;

    /// <summary>
    /// Creates the page.
    /// </summary>
    /// <param name="model">
    /// What it works with.
    /// </param>
    /// <param name="isPhone">
    /// Whether this device looks for the other one; by default as the app says.
    /// </param>
    public DeviceSyncView(DeviceSyncViewModel model, bool? isPhone = null)
    {
        IsPhone = isPhone ?? HostFeatures.Current.IsPhone;
        _model = model;
        _title.Classes.Add("TextSubhead");
        AutomationProperties.SetLiveSetting(_state, AutomationLiveSetting.Polite);
        Content = SettingsLayout.CardPage(IsPhone ? Strings.Sync_WithComputer : Strings.Sync_WithPhone, new SettingsCard(_state), _devices, _removed);
        ViewLifetime.While(this, () =>
        {
            Sync.Changed += Changed;
            _shell = this.FindAncestorOfType<ShellView>()?.DataContext as ShellViewModel;
            if (_shell is not null)
                _shell.PropertyChanged += ShellChanged;
            Listen();
            Render();
            _ = ReadDevicesAsync();
        }, () =>
        {
            Sync.Changed -= Changed;
            if (_shell is not null)
                _shell.PropertyChanged -= ShellChanged;
            _shell = null;
            if (!IsPhone)
                Sync.Close();
        });
        Render();
    }

    private bool IsPhone { get; }

    private DeviceSync Sync => _model.Sync;

    // The page stays in its tab when the owner goes to another one: the computer lets nobody in then.
    private void ShellChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ShellViewModel.SelectedTab))
            Listen();
        else if (e.PropertyName == nameof(ShellViewModel.IsInBackground) && _shell is { IsInBackground: false })
            Dispatcher.UIThread.Post(Refresh);
    }

    private void Listen()
    {
        if (IsPhone)
            return;
        if (_shell is null || _shell.SelectedTab.Stack.Top.View == this)
            Sync.Open();
        else
            Sync.Close();
    }

    // What was laid out while the app had no window has wrong sizes that nothing asks for again.
    private void Refresh()
    {
        _shown = null;
        Render();
        foreach (var part in this.GetVisualDescendants().OfType<Layoutable>())
            part.InvalidateMeasure();
        InvalidateMeasure();
    }

    private void Changed() => UiThread.Run(() =>
    {
        var over = !Sync.Status.IsRunning && Sync.Status.Phase != SyncPhase.Waiting;
        Render();
        if (over || Sync.Status.Offer is not null)
            _ = ReadDevicesAsync();
    });

    private async Task ReadDevicesAsync()
    {
        await ReadRemovedAsync();
        var known = await Sync.DevicesAsync();
        if (_known is not null && known is not null && _known.SequenceEqual(known))
            return;
        _known = known;
        _shown = null;
        Render();
    }

    // Only the sync deletes these, so only its page brings them back.
    private async Task ReadRemovedAsync()
    {
        var removed = await Sync.RemovedPlaylistsAsync();
        _removed.Children.Clear();
        foreach (var playlist in removed)
        {
            _removed.Children.Add(new SettingsRow(playlist.Name) { Description = Strings.Sync_PlaylistRemoved });
            _removed.Children.Add(new SettingsRow(Strings.Sync_PlaylistBringBack, activate: async () =>
            {
                await Sync.BringBackAsync(playlist.Uid);
                await ReadRemovedAsync();
            }) { Name = "SyncBringBack" });
        }

        _removed.IsVisible = removed.Count > 0;
    }

    private void Render()
    {
        // A phone with its screen off: the page is drawn when the owner is back.
        if (_shell is { IsInBackground: true } && IsPhone)
            return;
        var status = Sync.Status;
        var works = status.IsRunning || IsPhone && status.Phase == SyncPhase.Waiting;
        // While it works only the numbers change.
        object shape = works ? (status.Phase == SyncPhase.Waiting, status.Device) : (status, _model.Message);
        if (!Equals(_shown, shape))
        {
            _shown = shape;
            _state.Children.Clear();
            _state.Children.AddRange(works ? Working(status) : status.Phase switch
            {
                SyncPhase.Done => Done(status),
                SyncPhase.Stopped => Stopped(status),
                _ => IsPhone ? PhoneStart() : ComputerStart(status),
            });
            RenderDevices(works);
        }

        if (!works)
            return;
        var counted = status.Phase is SyncPhase.Copying or SyncPhase.Applying && status.Total > 0;
        _progress.Report(SyncTexts.Phase(status), status.Done, counted ? status.Total : null);
        _title.Text = status.Title;
        _title.IsVisible = !string.IsNullOrEmpty(status.Title);
    }

    private IEnumerable<Control> PhoneStart()
    {
        var known = _known?.Where(device => device.IsComputer).ToList() ?? [];
        foreach (var device in known)
            yield return Named("SyncNow", SettingsLayout.Button(Loc.Format(Strings.Sync_SyncNow, device.Name), () => Start(() => Sync.SyncAsync(device.Id)), "primary"));
        if (known.Count == 0)
            yield return SettingsLayout.Text(Strings.Sync_PhoneIntro);
        if (_known is null)
            yield return SettingsLayout.Text(Strings.Sync_NoSecrets);
        yield return SettingsLayout.Answers(
            Named("SyncScan", SettingsLayout.Button(Strings.Sync_Scan, () => _ = _model.ScanAsync(Render), known.Count == 0 ? "primary" : "secondary")),
            Named("SyncType", SettingsLayout.Button(Strings.Sync_Type, AskForCode, "secondary")));
        if (_model.Message is { } message)
            yield return SettingsLayout.Text(message);
        if (known.Count == 0)
            yield return SettingsLayout.Text(Strings.Sync_FirstAdds, "Subhead");
    }

    private IEnumerable<Control> ComputerStart(SyncStatus status)
    {
        if (status is { Offer: null, Failure: SyncFailure.NoNetwork })
        {
            yield return SettingsLayout.Text(Strings.Sync_NoNetworkYet);
            yield break;
        }

        if (status.Offer is not { } offer)
        {
            var preparing = new ProgressIndicator();
            preparing.Report(Strings.Sync_Opening, 0, null);
            yield return preparing;
            yield break;
        }

        if (_known is { Count: > 0 })
            yield return SettingsLayout.Text(Strings.Sync_ComputerKnown);
        yield return SettingsLayout.Text(Strings.Sync_ComputerIntro);
        yield return new QrPicture(offer.Picture, Strings.Sync_CodeName) { Name = "SyncCode", HorizontalAlignment = HorizontalAlignment.Left };
        yield return SettingsLayout.Text(Strings.Sync_TypedLabel, "Subhead");
        var typed = SettingsLayout.Text(offer.Typed, "Title1");
        typed.Name = "SyncTypedCode";
        yield return typed;
        if (_model.Message is { } message)
            yield return SettingsLayout.Text(message);
        yield return SettingsLayout.Text(Strings.Sync_FirstAdds, "Subhead");
    }

    private IEnumerable<Control> Working(SyncStatus status)
    {
        yield return _progress;
        yield return _title;
        if (status is { Phase: SyncPhase.Waiting, Device: not null })
            yield return SettingsLayout.Text(Strings.Sync_LookingHint, "Subhead");
        yield return Named("SyncCancel", SettingsLayout.Button(Strings.Sync_Cancel, Sync.Cancel, "secondary"));
    }

    private IEnumerable<Control> Done(SyncStatus status)
    {
        yield return SettingsLayout.Heading(Loc.Format(Strings.Sync_Done, status.Device ?? ""), "Headline", 2);
        foreach (var line in SyncTexts.Result(status.Result!))
            yield return SettingsLayout.Text(line);
        yield return Named("SyncDone", SettingsLayout.Button(Strings.Sync_Ok, Sync.Dismiss, "primary"));
    }

    private IEnumerable<Control> Stopped(SyncStatus status)
    {
        yield return SettingsLayout.Text(SyncTexts.Failure(status.Failure));
        yield return Named("SyncAgain", SettingsLayout.Button(Strings.Sync_Again, () =>
        {
            // The phone goes back to its buttons, the computer listens again.
            Sync.Dismiss();
            if (!IsPhone)
                Sync.Open();
        }, "primary"));
    }

    private void RenderDevices(bool busy)
    {
        _devices.Children.Clear();
        foreach (var device in _known ?? [])
        {
            _devices.Children.Add(new SettingsRow(device.Name) { Description = SyncTexts.Last(device) });
            if (_model.Settings is { } settings)
                AddSwitches(settings, device);
            _devices.Children.Add(new SettingsRow(Strings.Sync_Forget, activate: () => ConfirmForget(device)) { Name = "SyncForget", IsEnabled = !busy });
        }

        _devices.IsVisible = _devices.Children.Count > 0;
    }

    private void AddSwitches(ISettingsStore settings, SyncDevice device)
    {
        // What goes over by itself has nothing to say while nothing does.
        var needsAuto = new List<SettingsRow>();
        Add("Auto", Strings.Sync_Auto, Strings.Sync_AutoHint, SyncSwitches.Auto(device.Id));
        needsAuto.Add(Add("Playback", Strings.Sync_Playback, Strings.Sync_PlaybackHint, SyncSwitches.Playback(device.Id)));
        needsAuto.Add(Add("Mixes", Strings.Sync_Mixes, Strings.Sync_MixesHint, SyncSwitches.Mixes(device.Id)));
        Add("Music", Strings.Sync_Music, Strings.Sync_MusicHint, SyncSwitches.Music(device.Id));
        Follow();

        SettingsRow Add(string name, string label, string hint, SettingKey<bool> key)
        {
            SettingsRow row = null!;
            row = SettingsLayout.Toggle(label, () =>
            {
                var on = !settings.Get(key);
                row.IsOn = on;
                _ = settings.SetAsync(key, on);
                Follow();
            });
            row.Name = "Sync" + name;
            row.Description = hint;
            row.IsOn = settings.Get(key);
            _devices.Children.Add(row);
            return row;
        }

        void Follow()
        {
            var isOn = settings.Get(SyncSwitches.Auto(device.Id));
            foreach (var row in needsAuto)
                row.IsEnabled = isOn;
        }
    }

    private void Start(Func<Task> sync)
    {
        _model.Message = null;
        _ = sync();
    }

    private static Button Named(string name, Button button)
    {
        button.Name = name;
        return button;
    }

    private void AskForCode()
    {
        if (this.FindAncestorOfType<SheetHost>() is not { } host)
            return;
        var field = new TextBox { Name = "SyncCodeField", PlaceholderText = "XXXX-XXXX-XXXX-XXXX-XXXX-XXXX" };
        AutomationProperties.SetName(field, Strings.Sync_Type);
        var connect = Named("SyncConnect", SettingsLayout.Button(Strings.Sync_Connect, () =>
        {
            host.TryCloseTop();
            Start(() => Sync.PairAsync(field.Text));
        }, "primary"));
        connect.IsEnabled = false;
        field.TextChanged += (_, _) => connect.IsEnabled = !string.IsNullOrWhiteSpace(field.Text);
        field.FocusOnOpen();
        field.SubmitWith(connect);
        host.Show(new BottomSheet(SettingsLayout.Heading(Strings.Sync_Type),
            new StackPanel { Spacing = 8, Children = { SettingsLayout.Text(Strings.Sync_TypeHint), field } }, connect));
    }

    private void ConfirmForget(SyncDevice device)
    {
        if (this.FindAncestorOfType<SheetHost>() is not { } host)
            return;
        var confirm = Named("SyncForgetConfirm", SettingsLayout.Button(Strings.Sync_ForgetConfirm, async () =>
        {
            host.TryCloseTop();
            _model.Message = await Sync.ForgetAsync(device.Id) ? null : Strings.Sync_ForgetFailed;
            _shown = null;
            Render();
            await ReadDevicesAsync();
        }, "primary"));
        host.Show(new BottomSheet(SettingsLayout.Heading(Loc.Format(Strings.Sync_ForgetTitle, device.Name)), SettingsLayout.Text(Strings.Sync_ForgetText),
            SettingsLayout.Answers(confirm, SettingsLayout.Button(Strings.Settings_SoulseekNotNow, () => host.TryCloseTop(), "secondary"))));
    }
}
