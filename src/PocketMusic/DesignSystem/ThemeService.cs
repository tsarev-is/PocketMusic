using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Settings;
using PocketMusic.Core.Presentation.Color;

namespace PocketMusic.DesignSystem;

/// <summary>
/// Applies the saved appearance and coordinates application and screen accent resources.
/// </summary>
public sealed class ThemeService
{
    private readonly Application app;
    private readonly TimeProvider clock;
    private readonly ISettingsStore settings;
    private readonly Action<Appearance>? nativeTheme;
    private readonly List<AccentScope> scopes = [];

    /// <summary>
    /// Gets the appearance selected by the user.
    /// </summary>
    public Appearance Choice { get; private set; }

    /// <summary>
    /// Indicates whether artwork may override the theme accent.
    /// </summary>
    public bool ArtworkEnabled => settings.Get(SettingsKeys.CoverAccent);

    /// <summary>
    /// Gets the accent scope inherited throughout the application.
    /// </summary>
    public AccentScope Global { get; }

    /// <summary>
    /// Gets the colors of the backdrop under every screen.
    /// </summary>
    public AmbientColors Ambient { get; }

    /// <summary>
    /// Raised with the new application accent when the cover, the theme or the setting changes it.
    /// </summary>
    internal event Action<Rgb>? AccentChanged;

    /// <summary>
    /// Restores the saved theme and creates the application accent scope.
    /// </summary>
    public ThemeService(Application app, ISettingsStore settings, Action<Appearance>? nativeTheme = null, TimeProvider? clock = null)
    {
        this.clock = clock ?? TimeProvider.System;
        this.app = app;
        this.settings = settings;
        this.nativeTheme = nativeTheme;
        ApplyTheme(ToAppearance(settings.Get(SettingsKeys.Theme)));
        Global = new AccentScope(this, app.Resources);
        Ambient = new AmbientColors(page => AmbientBackdrop.Of(ArtworkEnabled ? page ?? Global.Palette : null, app.ActualThemeVariant == ThemeVariant.Dark));
        Ambient.Refresh(false);
        app.ActualThemeVariantChanged += (_, _) => Refresh();
        settings.Changed += OnSettingsChanged;
    }

    /// <summary>
    /// Persists the appearance and applies it to the application and native host.
    /// </summary>
    public Task ApplyAsync(Appearance choice) => settings.SetAsync(SettingsKeys.Theme, choice switch
    {
        Appearance.Dark => ThemeChoice.Dark,
        Appearance.Light => ThemeChoice.Light,
        _ => ThemeChoice.System,
    });

    private static Appearance ToAppearance(ThemeChoice value) => value switch
    {
        ThemeChoice.Dark => Appearance.Dark,
        ThemeChoice.Light => Appearance.Light,
        _ => Appearance.System,
    };

    private void ApplyTheme(Appearance choice)
    {
        Choice = choice;
        nativeTheme?.Invoke(choice);
        app.RequestedThemeVariant = choice switch
        { Appearance.Light => ThemeVariant.Light, Appearance.Dark => ThemeVariant.Dark, _ => ThemeVariant.Default };
    }

    /// <summary>
    /// Changes the saved accent preference and refreshes existing scopes.
    /// </summary>
    public Task SetArtworkEnabledAsync(bool enabled) => settings.SetAsync(SettingsKeys.CoverAccent, enabled);

    private void OnSettingsChanged(string key)
    {
        if (key == SettingsKeys.Theme.Name)
            ApplyOnUi(() => ApplyTheme(ToAppearance(settings.Get(SettingsKeys.Theme))));
        else if (key == SettingsKeys.CoverAccent.Name)
            ApplyOnUi(Refresh);
    }

    private static void ApplyOnUi(Action update)
    {
        if (Dispatcher.UIThread.CheckAccess()) update();
        else Dispatcher.UIThread.Post(update);
    }

    private void Refresh()
    {
        foreach (var scope in scopes) scope.Update(false);
    }

    /// <summary>
    /// Creates a local accent scope whose resources follow the screen's lifetime.
    /// </summary>
    public AccentScope ForScreen(Control screen) => new(this, screen.Resources, screen);

    /// <summary>
    /// Updates the native system bar appearance when the root theme changes.
    /// </summary>
    public static void FollowSystemBars(Control root, Action<bool>? nativeBars)
    {
        void ApplyBars()
        {
            bool dark = root.ActualThemeVariant == ThemeVariant.Dark;
            nativeBars?.Invoke(dark);
        }
        root.AttachedToVisualTree += (_, _) => ApplyBars();
        root.ActualThemeVariantChanged += (_, _) => ApplyBars();
    }

    /// <summary>
    /// Owns the accent brush for one resource dictionary and tracks its artwork requests.
    /// </summary>
    public sealed class AccentScope : IDisposable
    {
        private readonly ThemeService owner;
        private readonly IResourceDictionary resources;
        private readonly Control? screen;
        private readonly SolidColorBrush brush = new();
        private readonly long origin;
        private static readonly TimeSpan FrameTime = TimeSpan.FromMilliseconds(16);
        private ITimer? timer;
        private TimeSpan Elapsed => owner.clock.GetElapsedTime(origin);
        private AccentAnimator animator = new(default);
        private TimeSpan end;
        private ArtworkPalette? palette;
        private long revision;
        private bool disposed;

        /// <summary>
        /// Gets the colors of the cover the accent was taken from.
        /// </summary>
        internal ArtworkPalette? Palette => palette;

        internal AccentScope(ThemeService owner, IResourceDictionary resources, Control? screen = null)
        {
            this.owner = owner;
            origin = owner.clock.GetTimestamp();
            this.resources = resources;
            this.screen = screen;
            if (screen != null)
            {
                screen.AttachedToVisualTree += Attach;
                screen.DetachedFromVisualTree += Detach;
                screen.ActualThemeVariantChanged += ThemeChanged;
            }
            resources["Accent"] = brush;
            owner.scopes.Add(this);
            Update(false);
        }

        private void ThemeChanged(object? sender, EventArgs args) => Update(false);

        private void Attach(object? sender, VisualTreeAttachmentEventArgs args)
        {
            if (!owner.scopes.Contains(this)) owner.scopes.Add(this);
            Update(false);
        }

        private void Detach(object? sender, VisualTreeAttachmentEventArgs args)
        {
            owner.scopes.Remove(this);
            StopTimer();
        }

        /// <summary>
        /// Applies the palette if this request is still the latest one in the scope.
        /// </summary>
        public async Task LoadAsync(string id, Func<Stream> open, IArtworkPalette provider, CancellationToken token = default)
        {
            var request = ++revision;
            var result = await provider.ReadAsync(id, open, token);
            token.ThrowIfCancellationRequested();
            if (!disposed && request == revision) Set(result);
        }

        /// <summary>
        /// Retargets the accent to the supplied palette or the theme default.
        /// </summary>
        public void Set(ArtworkPalette? value)
        {
            revision++;
            palette = value;
            Update(owner.ArtworkEnabled);
        }

        internal void Update(bool animate)
        {
            bool dark = (screen?.ActualThemeVariant ?? owner.app.ActualThemeVariant) == ThemeVariant.Dark;
            var target = AccentResolver.Resolve(palette, dark, owner.ArtworkEnabled);
            var now = Elapsed;
            if (animate)
            {
                animator.Retarget(now, target, dark);
                end = now + Motion.Motion.Long;
                timer ??= owner.clock.CreateTimer(_ => Dispatcher.UIThread.Post(Paint), null, FrameTime, FrameTime);
            }
            else
            {
                animator = new(target);
                StopTimer();
            }
            Paint();
            if (screen is null && owner.Global is not null)
            {
                owner.Ambient.Refresh(animate);
                owner.AccentChanged?.Invoke(target);
            }
        }

        private void StopTimer()
        {
            timer?.Dispose();
            timer = null;
        }

        private void Paint()
        {
            if (disposed) return;
            var now = Elapsed;
            var color = animator.At(now).Packed;
            brush.Color = Avalonia.Media.Color.FromUInt32(0xff000000 | color);
            if (now >= end) StopTimer();
        }

        /// <summary>
        /// Releases animation and theme subscriptions and removes the scoped resource.
        /// </summary>
        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            if (screen != null)
            {
                screen.AttachedToVisualTree -= Attach;
                screen.DetachedFromVisualTree -= Detach;
                screen.ActualThemeVariantChanged -= ThemeChanged;
            }
            StopTimer();
            owner.scopes.Remove(this);
            if (resources.TryGetValue("Accent", out var value) && ReferenceEquals(value, brush)) resources.Remove("Accent");
        }
    }
}
