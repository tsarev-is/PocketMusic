using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.Controls.Presenters;
using Avalonia.Media;
using Avalonia.VisualTree;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using PocketMusic.Core.Extractor;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Platform;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.ViewModels;
using PocketMusic.Views;

namespace PocketMusic.Tests.Extractor;

public sealed class ExtractorSettingsViewTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 9, 4, 12, 0, TimeSpan.Zero);
    private static readonly ExtractorVersion Bundled = new("bundled-2026.11.23", "2026.11.23", true);
    private static readonly ExtractorVersion Downloaded = new("2026.12.06", "2026.12.06", false);

    [AvaloniaTest]
    public void CurrentDownloadedVersionShowsOriginChannelAndCheckTime()
    {
        var runtime = new FakeRuntime(new ExtractorStatus(Downloaded, Bundled, ExtractorChannel.Stable, true,
            false, new ExtractorCheck(Now, ExtractorUpdateResult.Current), null, Bundled.Id));
        WithView(runtime, (view, _) =>
        {
            Assert.Multiple(() =>
            {
                Assert.That(Text(view, "ActiveText"), Is.EqualTo("2026.12.06 · скачана"));
                Assert.That(Text(view, "PreviousText"), Is.EqualTo("Предыдущая версия: 2026.11.23"));
                Assert.That(Control<RadioButton>(view, "StableChannel").Content, Is.EqualTo("Стабильный"));
                Assert.That(Control<RadioButton>(view, "NightlyChannel").Content, Is.EqualTo("Ночной"));
                Assert.That(Control<RadioButton>(view, "StableChannel").IsChecked, Is.True);
                Assert.That(Control<RadioButton>(view, "NightlyChannel").IsChecked, Is.False);
                Assert.That(Text(view, "CheckResultText"), Is.EqualTo("Проверено сегодня в 04:12 · Установлена последняя версия"));
                Assert.That(Control<Button>(view, "RollbackButton").IsEffectivelyEnabled, Is.True);
            });
        });
    }

    [AvaloniaTest]
    public async Task CheckButtonDisablesDuringCheckAndSignatureRefusalIsVisibleAfterward()
    {
        var runtime = new FakeRuntime(BundledOnly() with { AutomaticUpdates = false });
        var (window, view, model) = ShowView(runtime);
        try
        {
            var button = Control<Button>(view, "CheckButton");
            var automatic = (SettingsRow)((SettingsCard)Control<ContentControl>(view, "AutomaticCheck").Content!).Children.Single();
            var presenter = automatic.FocusTarget.GetVisualDescendants().OfType<ContentPresenter>().Single();

            var check = model.CheckCommand.ExecuteAsync(null);
            try
            {
                Dispatcher.UIThread.RunJobs();
                Assert.Multiple(() =>
                {
                    Assert.That(Text(view, "CheckResultText"), Is.EqualTo("Проверяем…"));
                    Assert.That(button.IsEffectivelyEnabled, Is.False);
                    Assert.That(automatic.FocusTarget.IsEffectivelyEnabled, Is.False);
                    Assert.That(automatic.FocusTarget.Opacity, Is.EqualTo(0.38).Within(0.01));
                    // The brush transition may still be painting an intermediate color.
                    var background = presenter.GetBaseValue(ContentPresenter.BackgroundProperty);
                    Assert.That((background.Value as ISolidColorBrush)?.Color.A, Is.EqualTo(0));
                });
            }
            finally
            {
                runtime.Set(runtime.Status with
                {
                    IsChecking = false, LastCheck = new ExtractorCheck(Now, ExtractorUpdateResult.BadSignature),
                });
                runtime.Finished.SetResult(ExtractorUpdateResult.BadSignature);
                await check;
            }

            Dispatcher.UIThread.RunJobs();
            Assert.Multiple(() =>
            {
                Assert.That(Text(view, "CheckResultText"), Is.EqualTo("Проверено сегодня в 04:12 · Обновление отклонено: подпись не прошла проверку"));
                Assert.That(Text(view, "ActiveText"), Is.EqualTo("2026.11.23 · из приложения"));
                Assert.That(button.IsEffectivelyEnabled, Is.True);
            });
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public void AutomaticRollbackShowsTheReplacedVersionAndExplainsWhyRollbackIsDisabled()
    {
        var runtime = new FakeRuntime(BundledOnly() with
        {
            LastRollback = new ExtractorRollback(Downloaded.Number, Bundled.Number, true),
        });
        WithView(runtime, (view, _) =>
        {
            Assert.Multiple(() =>
            {
                Assert.That(Text(view, "CheckResultText"), Is.EqualTo("yt-dlp 2026.12.06 не справлялся со ссылками, вернули 2026.11.23"));
                Assert.That(Text(view, "RollbackHintText"), Is.EqualTo("Это версия из приложения, откатывать некуда"));
                Assert.That(Control<Button>(view, "RollbackButton").IsEffectivelyEnabled, Is.False);
            });
        });
    }

    [AvaloniaTest]
    public void FirstOpenShowsBundledStateAndPreferencesApplyImmediatelyWithoutUpdating()
    {
        var runtime = new FakeRuntime(BundledOnly());
        WithView(runtime, (view, _) =>
        {
            Control<RadioButton>(view, "NightlyChannel").IsChecked = true;
            var automatic = (SettingsRow)((SettingsCard)Control<ContentControl>(view, "AutomaticCheck").Content!).Children.Single();
            var peer = ControlAutomationPeer.CreatePeerForElement(automatic.FocusTarget);
            Assert.That(peer.GetChildren(), Is.Empty);
            Assert.That(peer.GetName(), Does.Contain("Проверять обновления автоматически").And.Contain("включён")
                .And.Contain("Раз в сутки по Wi-Fi"));
            ((Button)automatic.FocusTarget).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();

            Assert.Multiple(() =>
            {
                Assert.That(Text(view, "ActiveText"), Is.EqualTo("2026.11.23 · из приложения"));
                Assert.That(Text(view, "CheckResultText"), Is.EqualTo("Проверок пока не было"));
                Assert.That(Control<TextBlock>(view, "PreviousText").IsVisible, Is.False);
                Assert.That(Control<RadioButton>(view, "StableChannel").IsChecked, Is.False);
                Assert.That(Control<RadioButton>(view, "NightlyChannel").Bounds.Height, Is.GreaterThanOrEqualTo(48));
                Assert.That(runtime.Status.Channel, Is.EqualTo(ExtractorChannel.Nightly));
                Assert.That(runtime.Status.AutomaticUpdates, Is.False);
                Assert.That(peer.GetName(), Does.Contain("выключен"));
                Assert.That(runtime.Checks, Is.Zero);
            });
        });
    }

    [AvaloniaTest]
    public void RollbackButtonCallsRuntimeAndShowsManualResult()
    {
        var runtime = new FakeRuntime(BundledOnly() with
        {
            Active = Downloaded, Previous = Bundled, LastCheck = new ExtractorCheck(Now, ExtractorUpdateResult.Activated),
        });
        WithView(runtime, (view, model) =>
        {
            _ = model.RollbackCommand.ExecuteAsync(null);
            Dispatcher.UIThread.RunJobs();

            Assert.Multiple(() =>
            {
                Assert.That(Text(view, "CheckResultText"), Is.EqualTo("Откачено к 2026.11.23"));
                Assert.That(Control<TextBlock>(view, "PreviousText").IsVisible, Is.False);
                Assert.That(Control<Button>(view, "RollbackButton").IsEffectivelyEnabled, Is.False);
            });

            runtime.Set(runtime.Status with { LastCheck = new ExtractorCheck(Now.AddMinutes(1), ExtractorUpdateResult.Current) });
            Dispatcher.UIThread.RunJobs();
            Assert.That(Text(view, "CheckResultText"), Is.EqualTo("Проверено сегодня в 04:13 · Установлена последняя версия"));
        });
    }

    private static ExtractorStatus BundledOnly() => new(Bundled, null, ExtractorChannel.Stable, true, false, null, null, Bundled.Id);

    private static void WithView(FakeRuntime runtime, Action<ExtractorSettingsView, ExtractorSettingsViewModel> check)
    {
        var (window, view, model) = ShowView(runtime);
        try
        {
            check(view, model);
        }
        finally
        {
            window.Close();
        }
    }

    private static (Window Window, ExtractorSettingsView View, ExtractorSettingsViewModel Model) ShowView(FakeRuntime runtime)
    {
        var clock = new FakeTimeProvider(Now);
        clock.SetLocalTimeZone(TimeZoneInfo.Utc);
        var model = new ExtractorSettingsViewModel(runtime, clock, NullLogger<ExtractorSettingsViewModel>.Instance);
        var view = new ExtractorSettingsView { DataContext = model };
        var window = DesignTestApp.Show(view);
        Dispatcher.UIThread.RunJobs();
        return (window, view, model);
    }

    private static T Control<T>(Control view, string name) where T : Control => view.FindControl<T>(name)!;
    private static string? Text(Control view, string name) => Control<TextBlock>(view, name).Text;

    internal sealed class FakeRuntime(ExtractorStatus status) : IExtractorRuntime
    {
        public ExtractorStatus Status { get; private set; } = status;
        public ExtractorVersion ActiveVersion => Status.Active;
        public event EventHandler? StatusChanged;
        public int Checks { get; private set; }
        public TaskCompletionSource<ExtractorUpdateResult> Finished { get; } = new();
        public void Set(ExtractorStatus updated)
        {
            Status = updated;
            StatusChanged?.Invoke(this, EventArgs.Empty);
        }

        public Task<ExtractorUpdateResult> CheckForUpdateAsync(CancellationToken cancellationToken = default)
        {
            Checks++;
            Set(Status with { IsChecking = true });
            return Finished.Task;
        }

        public Task<bool> RollbackAsync(CancellationToken cancellationToken = default)
        {
            Set(Status with { Active = Bundled, Previous = null, LastRollback = new ExtractorRollback(Downloaded.Number, Bundled.Number, false, Now) });
            return Task.FromResult(true);
        }

        public void SetChannel(ExtractorChannel channel) => Set(Status with { Channel = channel });
        public void SetAutomaticUpdates(bool enabled) => Set(Status with { AutomaticUpdates = enabled });

        public Task EnsureReadyAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<ExtractorVersion> PinActiveVersionAsync(
            Func<ExtractorVersion, CancellationToken, Task> persist, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public IAsyncEnumerable<ExtractorLine> RunAsync(OutboundIntent? operation, OutboundProvider provider, IReadOnlyList<string> args, string stagingDir, string version,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task RecordExtractionAsync(string version, string linkIdentity, ExtractionOutcome outcome,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
