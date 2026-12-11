using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.ComponentModel;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Sources.Soulseek;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Core.Text;

namespace PocketMusic.Settings;

public sealed class SoulseekSettingsViewModel(SoulseekSession session, DownloadCoordinator downloads) : ObservableObject
{
    internal SoulseekSession Session => session;
    private bool _busy;
    private string? _message;

    internal bool Busy { get => _busy; private set => SetProperty(ref _busy, value); }
    internal string? Message { get => _message; private set => SetProperty(ref _message, value); }

    internal Task SignInAsync(string name, string password, CancellationToken token) => ApplyAsync(async () =>
    {
        var result = await session.SignInAsync(name, password, token);
        Message = result switch
        {
            SoulseekSignIn.Created => "Создана новая учётная запись Soulseek",
            SoulseekSignIn.InvalidUsername => "Недопустимое имя учётной записи Soulseek. Выберите другое имя",
            SoulseekSignIn.WrongPassword => "Неверный пароль Soulseek. Проверьте пароль или выберите другое имя",
            SoulseekSignIn.Unreachable => "Soulseek недоступен из текущей сети. Попробуйте позже",
            _ => null,
        };
        if (result is SoulseekSignIn.Connected or SoulseekSignIn.Created)
            await downloads.RefreshSoulseekJobsAsync();
    });

    internal Task SignOutAsync() => ApplyAsync(async () =>
    {
        await session.SignOutAsync();
        await downloads.RefreshSoulseekJobsAsync();
    });

    internal Task EnableAsync() => ApplyAsync(() => downloads.SetSoulseekAsync(!session.Preferences.Enabled));

    internal Task WifiAsync() => ApplyAsync(() => downloads.SetSoulseekWifiOnlyAsync(!session.Preferences.WifiOnly));

    internal Task ShareAsync(bool enabled, bool confirmed = false) => ApplyAsync(() => session.SetShareAsync(enabled, confirmed));

    internal Task LimitsAsync(int slots, int speed) => ApplyAsync(() => session.SetLimitsAsync(slots, speed));

    internal Task RetryAsync() => ApplyAsync(() => session.RetryAsync());

    private async Task ApplyAsync(Func<Task> action)
    {
        if (Busy)
            return;
        Busy = true;
        Message = null;
        try
        {
            await action();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Message = "Soulseek недоступен из текущей сети. Попробуйте позже";
        }
        finally
        {
            Busy = false;
        }
    }
}

public sealed class SoulseekSettingsView : UserControl
{
    private const string ShareLabel = "Раздавать коллекцию";
    private const string ShareHint = "Некоторые пиры не отдают файлы тем, кто ничего не раздаёт";
    private const string SlotsLabel = "Одновременные отдачи";
    private const string SpeedLabel = "Скорость отдачи";

    public SoulseekSettingsView(SoulseekSettingsViewModel model)
    {
        var session = model.Session;
        var lifetime = new CancellationTokenSource();
        var status = SettingsLayout.Text("");
        var message = SettingsLayout.Text("");
        AutomationProperties.SetLiveSetting(message, AutomationLiveSetting.Polite);
        var name = new TextBox { Name = "SoulseekName", PlaceholderText = "Имя учётной записи" };
        var password = new TextBox { Name = "SoulseekPassword", PlaceholderText = "Пароль", PasswordChar = '●' };
        AutomationProperties.SetName(name, name.PlaceholderText);
        AutomationProperties.SetName(password, password.PlaceholderText);
        uint attempt = 0;
        var enter = SettingsLayout.Button("Войти", async () =>
        {
            var current = ++attempt;
            var secret = password.Text ?? "";
            await model.SignInAsync(name.Text ?? "", secret, lifetime.Token);
            if (current == attempt && session.SignedIn)
                password.Text = "";
        }, "primary");
        enter.Name = "SoulseekSignIn";
        var retry = SettingsLayout.Button("Повторить", () =>
        {
            if (session.SignedIn)
                _ = model.RetryAsync();
            else
                enter.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        });
        var signOut = new SettingsRow("Выйти", activate: () => _ = model.SignOutAsync());
        var enabled = SettingsView.Toggle("Soulseek", () => _ = model.EnableAsync());
        var wifi = SettingsView.Toggle("Только по Wi-Fi", () => _ = model.WifiAsync());
        var share = SettingsView.Toggle(ShareLabel, () =>
        {
            if (session.Preferences.Share || session.Preferences.ShareConfirmed)
                _ = model.ShareAsync(!session.Preferences.Share);
            else if (this.FindAncestorOfType<SheetHost>() is { } host)
                ShowShareConfirmation(host, model);
        });
        share.Name = "SoulseekShare";
        share.Description = ShareHint;
        var sharing = SettingsLayout.Text("", "Subhead");
        var slots = new SettingsRow(SlotsLabel, activate: () => ShowLimits(slots: true));
        var speed = new SettingsRow(SpeedLabel, activate: () => ShowLimits(slots: false));
        Content = SettingsLayout.Page("Soulseek", enabled, status, name, password, enter, message, retry, signOut, wifi, share, sharing, slots, speed);

        name.TextChanged += (_, _) => Render();
        password.TextChanged += (_, _) => Render();
        AttachedToVisualTree += async (_, _) =>
        {
            if (lifetime.IsCancellationRequested)
            {
                lifetime.Dispose();
                lifetime = new();
            }
            session.Changed += SessionChanged;
            model.PropertyChanged += ModelChanged;
            await session.Ready;
            if (string.IsNullOrEmpty(name.Text))
                name.Text = session.Preferences.Name;
            Render();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            session.Changed -= SessionChanged;
            model.PropertyChanged -= ModelChanged;
            lifetime.Cancel();
            password.Text = "";
        };
        Render();

        void SessionChanged(object? sender, EventArgs args) => Dispatcher.UIThread.Post(Render);

        void ModelChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args) => Render();

        void Render()
        {
            var preferences = session.Preferences;
            enabled.IsOn = preferences.Enabled;
            wifi.IsOn = preferences.WifiOnly;
            share.IsOn = preferences.Share;
            slots.Value = preferences.Slots.ToString(System.Globalization.CultureInfo.InvariantCulture);
            speed.Value = preferences.Speed == 0 ? "Без ограничения" : $"{preferences.Speed} КБ/с";
            sharing.IsVisible = preferences.Share;
            sharing.Text = session.SharingUnavailable ? "Раздача недоступна" :
                session.SharingActive ? "Раздача включена · активна" : "Раздача: включена · сейчас не активна";
            status.Text = !preferences.Enabled ? "Soulseek выключен" : session.Status switch
            {
                SoulseekAccountStatus.Connected => $"Подключено · {preferences.Name}",
                SoulseekAccountStatus.Connecting => "Подключаемся…",
                SoulseekAccountStatus.ConnectionLost => "Соединение потеряно",
                SoulseekAccountStatus.Idle => "Не подключено · подключится при поиске",
                _ => "Не выполнен вход",
            };
            message.Text = model.Message;
            message.IsVisible = !string.IsNullOrEmpty(model.Message);
            var showLogin = preferences.Enabled && !session.SignedIn;
            name.IsVisible = password.IsVisible = enter.IsVisible = showLogin;
            signOut.IsVisible = preferences.Enabled && session.SignedIn;
            name.IsEnabled = password.IsEnabled = enabled.IsEnabled = wifi.IsEnabled = signOut.IsEnabled = !model.Busy;
            share.IsEnabled = slots.IsEnabled = speed.IsEnabled = preferences.Enabled && session.SignedIn && !model.Busy;
            enter.IsEnabled = !model.Busy && !string.IsNullOrWhiteSpace(name.Text) && !string.IsNullOrEmpty(password.Text);
            retry.IsVisible = preferences.Enabled && !model.Busy && (session.Status == SoulseekAccountStatus.ConnectionLost ||
                model.Message == "Soulseek недоступен из текущей сети. Попробуйте позже");
            retry.IsEnabled = session.SignedIn || enter.IsEnabled;
        }

        void ShowLimits(bool slots)
        {
            if (this.FindAncestorOfType<SheetHost>() is not { } host)
                return;
            var current = session.Preferences;
            var title = slots ? SlotsLabel : SpeedLabel;
            var value = new NumericUpDown
            {
                Minimum = slots ? 1 : 100, Maximum = slots ? 5 : int.MaxValue, Increment = slots ? 1 : 100,
                ShowButtonSpinner = false, FormatString = "0", Value = slots ? current.Slots : current.Speed == 0 ? 500 : current.Speed,
            };
            AutomationProperties.SetName(value, slots ? title : title + ", КБ/с");
            var save = SettingsLayout.Button("Сохранить", async () =>
            {
                if (value.Value is not { } selected)
                    return;
                await model.LimitsAsync(slots ? (int)selected : current.Slots, slots ? current.Speed : (int)selected);
                host.TryCloseTop();
            }, "primary");
            var body = new StackPanel { Spacing = 8, Children = { value } };
            if (!slots)
                body.Children.Add(new SettingsRow("Без ограничения", activate: async () =>
                {
                    await model.LimitsAsync(current.Slots, 0);
                    host.TryCloseTop();
                }));
            host.Show(new BottomSheet(SettingsLayout.Heading(title), body, save));
        }
    }

    internal static BottomSheet ShowShareConfirmation(SheetHost host, SoulseekSettingsViewModel model)
    {
        var stop = new CancellationTokenSource();
        var count = SettingsLayout.Text("");
        count.Name = "SoulseekShareSummary";
        var skeletons = new StackPanel { Spacing = 8, Children = { new Skeleton { Width = 128, Height = 14, HorizontalAlignment = HorizontalAlignment.Left },
            new Skeleton { Width = 88, Height = 14, HorizontalAlignment = HorizontalAlignment.Left } } };
        AutomationProperties.SetAccessibilityView(skeletons, AccessibilityView.Raw);
        var folder = SettingsLayout.Text("Папка Library/", "Headline");
        var body = new StackPanel { Spacing = 12, Children =
        {
            folder, skeletons, count,
            SettingsLayout.Text("Пиры видят имена папок и файлов."),
            SettingsLayout.Text("Раздача работает только по Wi-Fi, пока клиент Soulseek подключён."),
        } };
        var confirm = new Button { Name = "SoulseekConfirmShare", Content = "Раздавать", IsEnabled = false,
            HorizontalAlignment = HorizontalAlignment.Stretch };
        confirm.Classes.Add("primary");
        var cancel = SettingsLayout.Button("Не сейчас", () => host.TryCloseTop());
        var buttons = new StackPanel { Spacing = 4, Children = { confirm, cancel } };
        var sheet = new BottomSheet(SettingsLayout.Heading(ShareLabel), body, buttons);
        confirm.Click += async (_, _) =>
        {
            confirm.IsEnabled = false;
            host.TryCloseTop();
            await model.ShareAsync(true, confirmed: true);
        };
        host.Closed += Closed;
        host.Show(sheet);
        _ = CountAsync();
        return sheet;

        async Task CountAsync()
        {
            try
            {
                var summary = await model.Session.ShareSummaryAsync(stop.Token);
                if (stop.IsCancellationRequested)
                    return;
                count.Text = $"{RuPlural.File.Count(summary.Files)} · {SettingsText.Size(summary.Bytes)}";
                AutomationProperties.SetAccessibilityView(folder, AccessibilityView.Raw);
                AutomationProperties.SetName(count, $"Папка Library/, {RuPlural.File.Count(summary.Files)}, {SettingsText.Size(summary.Bytes)}");
                confirm.IsEnabled = true;
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                count.Text = "Не удалось подсчитать файлы";
            }
            finally
            {
                skeletons.IsVisible = false;
            }
        }

        void Closed(BottomSheet closing)
        {
            if (closing != sheet)
                return;
            host.Closed -= Closed;
            stop.Cancel();
            stop.Dispose();
        }
    }
}
