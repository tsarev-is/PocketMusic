using Android.App;
using Android.Appwidget;
using Android.Content;
using Android.Graphics;
using Android.Util;
using Android.Views;
using Android.Widget;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Library.Artwork;
using PocketMusic.Core.Playback;
using PocketMusic.DesignSystem;

namespace PocketMusic.Android.Widget;

internal sealed class WidgetRenderer
{
    internal const string OpenExtra = "open";
    internal const string OpenPlayer = "now-playing";
    private const PendingIntentFlags Flags = PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent;
    private const int CoverPixels = 256;
    private readonly Context _context;
    private readonly WidgetContent _content;
    private readonly ThumbnailCache _thumbnails;
    private readonly ILogger<WidgetRenderer> _log;
    private volatile string? _missingCover;

    public WidgetRenderer(Context context, WidgetContent content, ThumbnailCache thumbnails, ILogger<WidgetRenderer> log, TimeProvider clock)
    {
        _context = context;
        _content = content;
        _thumbnails = thumbnails;
        _log = log;
        Updates = new(clock, RenderAsync);
        thumbnails.Rendered += hash =>
        {
            if (hash == _missingCover)
                _ = Updates.RefreshAsync();
        };
    }

    internal WidgetUpdates Updates { get; }

    private async Task RenderAsync(WidgetState? live)
    {
        try
        {
            using var provider = new ComponentName(_context.PackageName!, PlaybackWidgetProvider.JavaName);
            var manager = AppWidgetManager.GetInstance(_context);
            if (manager?.GetAppWidgetIds(provider) is not { Length: > 0 } ids)
                return;

            var state = await _content.ReadAsync(live).ConfigureAwait(false);
            using var cover = Cover(state);
            var layouts = new Dictionary<SizeF, RemoteViews>();
            try
            {
                layouts.Add(new SizeF(220, 48), Layout(state, cover));
                // The cover follows the height until it reaches the space reserved for three 48 dp buttons.
                foreach (var width in new[] { 220, 250, 274, 294, 324 })
                    layouts.Add(new SizeF(width, 110), Layout(state, cover, width - 3 * 48));
                using var views = new RemoteViews(layouts);
                manager.UpdateAppWidget(ids, views);
            }
            finally
            {
                foreach (var (size, layout) in layouts)
                {
                    size.Dispose();
                    layout.Dispose();
                }
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _log.LogWarning(exception, "Could not render the playback widget.");
        }
    }

    private Bitmap Cover(WidgetState state)
    {
        _missingCover = null;
        if (state.ArtworkHash is { } hash)
        {
            // Never make a play/pause change wait for a scan or for the original file to be read.
            var path = _thumbnails.GetPath(hash, ThumbnailSizes.Large);
            if (!File.Exists(path))
            {
                _missingCover = hash;
                _thumbnails.Enqueue([hash]);
                path = _thumbnails.GetPath(hash, ThumbnailSizes.Small);
            }

            if (File.Exists(path) && BitmapFactory.DecodeFile(path) is { } image)
            {
                if (Math.Max(image.Width, image.Height) == CoverPixels)
                    return image;
                using (image)
                {
                    var scale = (double)CoverPixels / Math.Max(image.Width, image.Height);
                    var width = Math.Max(1, (int)Math.Round(image.Width * scale));
                    var height = Math.Max(1, (int)Math.Round(image.Height * scale));
                    return Bitmap.CreateScaledBitmap(image, width, height, true)!;
                }
            }
        }

        using var source = PlaceholderImages.Open(state.Placeholder);
        using var options = new BitmapFactory.Options { InSampleSize = PlaceholderImages.FullPixels / CoverPixels };
        return BitmapFactory.DecodeStream(source, null, options)!;
    }

    private RemoteViews Layout(WidgetState state, Bitmap cover, int? coverLimitDp = null)
    {
        var large = coverLimitDp.HasValue;
        var views = new RemoteViews(_context.PackageName, large ? Resource.Layout.widget_large : Resource.Layout.widget_small);
        // The texts of the interface language of this render; the layout's own labels would come from the launcher's choice.
        var texts = Shell.AndroidLanguage.Texts(_context);
        var empty = texts.GetString(Resource.String.widget_empty);
        views.SetImageViewBitmap(Resource.Id.widget_art, cover);
        // Give the full prompt room beside the two disabled skip buttons on a narrow launcher.
        if (!large)
            views.SetViewVisibility(Resource.Id.widget_art, state.OpensPlayer ? ViewStates.Visible : ViewStates.Gone);
        views.SetTextViewText(Resource.Id.widget_title, state.Title ?? empty);
        views.SetInt(Resource.Id.widget_title, "setMaxLines", state.OpensPlayer ? 1 : 3);
        views.SetTextViewText(Resource.Id.widget_artist, state.Artist ?? string.Empty);
        views.SetViewVisibility(Resource.Id.widget_artist, string.IsNullOrEmpty(state.Artist) ? ViewStates.Gone : ViewStates.Visible);

        using var launch = new Intent(_context, typeof(MainActivity)).PutExtra(OpenExtra, OpenPlayer);
        using var open = PendingIntent.GetActivity(_context, Resource.Id.widget_info, launch, Flags);
        views.SetOnClickPendingIntent(Resource.Id.widget_info, open);
        if (coverLimitDp is { } limit)
        {
            views.SetIntDimen(Resource.Id.widget_art, "setMaxWidth", limit, (int)ComplexUnitType.Dip);
            views.SetOnClickPendingIntent(Resource.Id.widget_art, open);
            views.SetViewVisibility(Resource.Id.widget_like, state.CanLike ? ViewStates.Visible : ViewStates.Gone);
            views.SetContentDescription(Resource.Id.widget_art, state.OpensPlayer ? texts.GetString(Resource.String.widget_open) : empty);
            var liked = state.Liked == true;
            views.SetImageViewResource(Resource.Id.widget_like, liked ? Resource.Drawable.widget_liked : Resource.Drawable.widget_like);
            views.SetContentDescription(Resource.Id.widget_like, texts.GetString(liked ? Resource.String.widget_unlike : Resource.String.widget_like));
            using var like = state.CanLike ? Favorite(state.TrackId!.Value, !liked) : null;
            Button(Resource.Id.widget_like, like);
        }

        using var previous = state.CanSkip ? Skip(WidgetActionReceiver.Previous) : null;
        using var next = state.CanSkipNext ? Skip(WidgetActionReceiver.Next) : null;
        Button(Resource.Id.widget_previous, previous);
        Button(Resource.Id.widget_next, next);
        views.SetContentDescription(Resource.Id.widget_previous, texts.GetString(Resource.String.widget_previous));
        views.SetContentDescription(Resource.Id.widget_next, texts.GetString(Resource.String.widget_next));
        views.SetImageViewResource(Resource.Id.widget_play, state.IsPlaying ? Resource.Drawable.widget_pause : Resource.Drawable.widget_play);
        views.SetContentDescription(Resource.Id.widget_play, texts.GetString(state.IsPlaying ? Resource.String.widget_pause : Resource.String.widget_play));
        views.SetViewVisibility(Resource.Id.widget_play, state.OpensPlayer ? ViewStates.Visible : ViewStates.Gone);
        using var toggle = state.OpensPlayer ? PlayPause() : null;
        Button(Resource.Id.widget_play, toggle);
        return views;

        void Button(int id, PendingIntent? action)
        {
            views.SetOnClickPendingIntent(id, action);
            views.SetBoolean(id, "setEnabled", action is not null);
            views.SetInt(id, "setImageAlpha", action is null ? 97 : 255);
        }
    }

    // ▶ starts the playback service itself, without a receiver in between: a process that is not running comes up as the service
    // that resumes the saved queue. Its own action lets the service hold the foreground at once and let go when nothing can play.
    private PendingIntent? PlayPause()
    {
        using var intent = new Intent(_context, typeof(Playback.PlaybackService)).SetAction(Playback.PlaybackService.WidgetPlayAction)!;
        return PendingIntent.GetForegroundService(_context, Resource.Id.widget_play, intent, Flags);
    }

    // Media3's receiver drops skip events on API 26+. A paused skip must not start a foreground service.
    private PendingIntent? Skip(string action)
    {
        using var intent = new Intent(_context, typeof(WidgetActionReceiver)).SetAction(action);
        return PendingIntent.GetBroadcast(_context, 0, intent!, Flags);
    }

    private PendingIntent? Favorite(long id, bool liked)
    {
        // Extras alone do not distinguish PendingIntents. Keep an older view's action intact during a refresh.
        using var intent = new Intent(_context, typeof(WidgetActionReceiver)).SetAction(WidgetActionReceiver.Like)!
            .SetIdentifier(FormattableString.Invariant($"{id}:{liked}"))!
            .PutExtra("track", id).PutExtra("liked", liked);
        return PendingIntent.GetBroadcast(_context, Resource.Id.widget_like, intent, Flags);
    }
}
