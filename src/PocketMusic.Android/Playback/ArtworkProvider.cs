using System.Globalization;
using Android.Content;
using Android.Database;
using Android.Graphics;
using Android.OS;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Library.Artwork;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Playback.Car;
using PocketMusic.Core.Presentation;
using PocketMusic.DesignSystem;
using Uri = Android.Net.Uri;

namespace PocketMusic.Android.Playback;

/// <summary>
/// Gives Android Auto the covers of the tree by <see cref="CarArtwork"/> addresses. It is not exported: only the addresses that
/// <see cref="LibraryCallback"/> granted can be opened, only for reading, and an address never names a file.
/// </summary>
[ContentProvider([CarArtwork.Authority], Name = "com.pocketmusic.playback.ArtworkProvider", Exported = false, GrantUriPermissions = true)]
public sealed class ArtworkProvider : ContentProvider
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    /// <inheritdoc />
    public override bool OnCreate() => true;

    /// <inheritdoc />
    public override ParcelFileDescriptor? OpenFile(Uri uri, string mode)
    {
        if (mode != "r" || CarArtwork.Parse(uri.PathSegments?.ToArray()) is not { } artwork)
        {
            throw new Java.IO.FileNotFoundException("There is no such picture.");
        }

        string? path = null;
        try
        {
            // A binder thread: it waits for the thumbnail, but not forever.
            using var patience = new CancellationTokenSource(Patience);
            path = Task.Run(() => FindAsync(artwork, patience.Token), patience.Token).WaitAsync(patience.Token).GetAwaiter().GetResult();
        }
        catch (Exception exception) when (exception is System.OperationCanceledException or CarUnavailableException)
        {
            // The library is closed or the disk is slow: the car shows its own picture.
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            MainApplication.Services.GetRequiredService<ILogger<ArtworkProvider>>().LogWarning(exception, "A picture for Android Auto could not be prepared.");
        }

        if (path is null)
        {
            throw new Java.IO.FileNotFoundException("There is no such picture.");
        }

        using var file = new Java.IO.File(path);
        return ParcelFileDescriptor.Open(file, ParcelFileMode.ReadOnly);
    }

    /// <inheritdoc />
    public override string? GetType(Uri uri) => CarArtwork.Parse(uri.PathSegments?.ToArray()) is null ? null : "image/*";

    /// <inheritdoc />
    public override ICursor? Query(Uri uri, string[]? projection, string? selection, string[]? selectionArgs, string? sortOrder) => null;

    /// <inheritdoc />
    public override Uri? Insert(Uri uri, ContentValues? values) => null;

    /// <inheritdoc />
    public override int Update(Uri uri, ContentValues? values, string? selection, string[]? selectionArgs) => 0;

    /// <inheritdoc />
    public override int Delete(Uri uri, string? selection, string[]? selectionArgs) => 0;

    private static async Task<string?> FindAsync(CarArtwork artwork, CancellationToken cancellationToken)
    {
        var services = MainApplication.Services;
        if (await services.GetRequiredService<CarCatalogue>().CoverAsync(artwork, cancellationToken).ConfigureAwait(false) is not { } cover)
        {
            return null;
        }

        return (cover.File is { } own ? OwnCover(services, artwork, own) : null)
            ?? (cover.Hash is { } hash ? await services.GetRequiredService<ThumbnailCache>().GetThumbnailAsync(hash, CarArtwork.Pixels, cancellationToken).ConfigureAwait(false) : null)
            ?? Placeholder(services, cover.Placeholder);
    }

    // The cover the owner chose for a playlist may be a photo of any size.
    private static string? OwnCover(IServiceProvider services, CarArtwork artwork, string source)
    {
        try
        {
            var files = services.GetRequiredService<IPublishFileSystem>();
            if (!files.FileExists(source))
            {
                return null;
            }

            var bytes = files.ReadBytes(source);
            var hash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes));
            var target = System.IO.Path.Combine(Folder(services), string.Create(CultureInfo.InvariantCulture, $"playlist-{artwork.Id}-{hash[..16]}.jpg"));
            return File.Exists(target) || Publish(target, temporary => services.GetRequiredService<IThumbnailRenderer>().TryRender(bytes, CarArtwork.Pixels, temporary)) ? target : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // The covers of the tracks, or the placeholder, stand in for it.
            services.GetRequiredService<ILogger<ArtworkProvider>>().LogWarning(exception, "The cover of a playlist could not be read.");
            return null;
        }
    }

    private static string Placeholder(IServiceProvider services, PlaceholderArt art)
    {
        var target = System.IO.Path.Combine(Folder(services), System.IO.Path.ChangeExtension(ArtworkPlaceholders.FileName(art), ".png"));
        if (!File.Exists(target))
        {
            Publish(target, temporary =>
            {
                using var source = PlaceholderImages.Open(art);
                using var full = BitmapFactory.DecodeStream(source) ?? throw new InvalidDataException("The placeholder does not decode.");
                using var small = Bitmap.CreateScaledBitmap(full, CarArtwork.Pixels, CarArtwork.Pixels, true)!;
                using var stream = File.Create(temporary);
                return small.Compress(Bitmap.CompressFormat.Png!, 100, stream);
            });
        }

        return target;
    }

    // Written aside and moved: another binder thread never opens a half of a picture.
    private static bool Publish(string target, Func<string, bool> write)
    {
        var temporary = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            if (!write(temporary))
            {
                return false;
            }

            File.Move(temporary, target, overwrite: true);
            return true;
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    // Inside the thumbnail cache: «Очистить кэш» counts and removes these pictures with the rest.
    private static string Folder(IServiceProvider services) =>
        Directory.CreateDirectory(System.IO.Path.Combine(services.GetRequiredService<ThumbnailCache>().Directory, "car")).FullName;
}
