using Path = System.IO.Path;
using Android.Content;
using Android.Graphics;
using Android.Media;
using Microsoft.Extensions.Logging;
using PocketMusic.Library;

namespace PocketMusic.Android;

internal sealed class AndroidCoverPicker(ILogger<AndroidCoverPicker> logger) : IImagePicker
{
    internal const int Request = 10473;
    private TaskCompletionSource<global::Android.Net.Uri?>? pending;
    private MainActivity? owner;

    public async Task<string?> PickCoverAsync(long playlist)
    {
        if (MainActivity.Current is not { } activity || pending != null) return null;
        var result = new TaskCompletionSource<global::Android.Net.Uri?>(TaskCreationOptions.RunContinuationsAsynchronously);
        pending = result;
        owner = activity;
        try
        {
            using var intent = new Intent("android.provider.action.PICK_IMAGES");
            intent.SetType("image/*");
            activity.StartActivityForResult(intent, Request);
            var uri = await result.Task;
            if (uri == null) return null;
            var context = activity.ApplicationContext!;
            return await Task.Run(() => Copy(context, uri, playlist));
        }
        finally { pending = null; owner = null; }
    }

    public async Task<byte[]?> PickImageBytesAsync(int maxBytes)
    {
        if (MainActivity.Current is not { } activity || pending != null) return null;
        var result = new TaskCompletionSource<global::Android.Net.Uri?>(TaskCreationOptions.RunContinuationsAsynchronously);
        pending = result;
        owner = activity;
        try
        {
            using var intent = new Intent("android.provider.action.PICK_IMAGES");
            intent.SetType("image/*");
            activity.StartActivityForResult(intent, Request);
            var uri = await result.Task;
            if (uri == null) return null;
            var resolver = activity.ApplicationContext!.ContentResolver!;
            // The bytes of the file as it is: the editor checks its format itself and decodes it only once, off the UI thread.
            return await Task.Run(() =>
            {
                using var input = resolver.OpenInputStream(uri) ?? throw new IOException("The picture cannot be opened.");
                using var copy = new MemoryStream();
                var buffer = new byte[81920];
                int read;
                while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
                {
                    if (copy.Length + read > maxBytes) return null;
                    copy.Write(buffer, 0, read);
                }
                return copy.ToArray();
            });
        }
        catch (Exception exception) when (exception is IOException or Java.Lang.Exception or UnauthorizedAccessException)
        {
            logger.LogWarning(exception, "The chosen picture could not be read.");
            return null;
        }
        finally { pending = null; owner = null; }
    }

    internal void Complete(global::Android.Net.Uri? uri) => pending?.TrySetResult(uri);

    /// <summary>
    /// Ends the choice the activity that goes was asked for: its answer comes to no other one.
    /// </summary>
    internal void Destroy(MainActivity activity)
    {
        if (owner == activity) Complete(null);
    }

    private string Copy(Context context, global::Android.Net.Uri uri, long playlist)
    {
        var resolver = context.ContentResolver!;
        using var bounds = new BitmapFactory.Options { InJustDecodeBounds = true };
        using (var stream = resolver.OpenInputStream(uri)) BitmapFactory.DecodeStream(stream, null, bounds)?.Dispose();
        var sample = 1;
        while (Math.Max(bounds.OutWidth, bounds.OutHeight) / sample > 2048) sample *= 2;
        using var options = new BitmapFactory.Options { InSampleSize = sample };
        using var input = resolver.OpenInputStream(uri);
        using var bitmap = BitmapFactory.DecodeStream(input, null, options) ?? throw new IOException("Unable to decode the playlist cover.");
        using var scaled = DrawCover(bitmap, ReadOrientation(resolver, uri));
        var directory = Path.Combine(context.FilesDir!.AbsolutePath, "playlist-covers");
        Directory.CreateDirectory(directory);
        // A new picture has a new name: what shows or keeps the old one knows it by its path.
        var earlier = Directory.EnumerateFiles(directory, playlist + "-*.jpg").Append(Path.Combine(directory, playlist + ".jpg"))
            .Where(File.Exists).OrderByDescending(File.GetLastWriteTimeUtc).ToList();
        var path = Path.Combine(directory, playlist + "-" + Guid.NewGuid().ToString("N") + ".jpg");
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var output = File.Create(temp))
                if (!scaled.Compress(Bitmap.CompressFormat.Jpeg!, 90, output)) throw new IOException("Unable to store the playlist cover.");
            File.Move(temp, path, true);
            // The last one is still the cover of the playlist until this one is saved.
            foreach (var old in earlier.Skip(1)) File.Delete(old);
            return path;
        }
        finally { File.Delete(temp); }
    }

    private int ReadOrientation(ContentResolver resolver, global::Android.Net.Uri uri)
    {
        try
        {
            using var metadata = resolver.OpenInputStream(uri);
            if (metadata == null) return 1;
            using var exif = new ExifInterface(metadata);
            return exif.GetAttributeInt(ExifInterface.TagOrientation, 1);
        }
        catch (Exception exception) when (exception is IOException or Java.IO.IOException)
        {
            logger.LogDebug(exception, "Playlist cover has no readable orientation metadata.");
            return 1;
        }
    }

    private static Bitmap DrawCover(Bitmap bitmap, int orientation)
    {
        float width = bitmap.Width, height = bitmap.Height;
        var scale = Math.Min(1f, 1024 / Math.Max(width, height));
        bool swap = orientation is >= 5 and <= 8;
        var output = Bitmap.CreateBitmap(Math.Max(1, (int)Math.Round((swap ? height : width) * scale)),
            Math.Max(1, (int)Math.Round((swap ? width : height) * scale)), Bitmap.Config.Argb8888!);
        try
        {
            // Map the three source corners to their upright positions, including mirrored EXIF orientations.
            float[] corners = orientation switch
            {
                2 => [width, 0, 0, 0, width, height],
                3 => [width, height, 0, height, width, 0],
                4 => [0, height, width, height, 0, 0],
                5 => [0, 0, 0, width, height, 0],
                6 => [height, 0, height, width, 0, 0],
                7 => [height, width, height, 0, 0, width],
                8 => [0, width, 0, 0, height, width],
                _ => [0, 0, width, 0, 0, height],
            };
            for (int i = 0; i < corners.Length; i += 2)
            {
                corners[i] *= output.Width / (swap ? height : width);
                corners[i + 1] *= output.Height / (swap ? width : height);
            }
            using var transform = new Matrix();
            transform.SetPolyToPoly([0, 0, width, 0, 0, height], 0, corners, 0, 3);
            using var canvas = new Canvas(output);
            canvas.DrawColor(Color.White);
            using var paint = new Paint(PaintFlags.FilterBitmap);
            canvas.DrawBitmap(bitmap, transform, paint);
            return output;
        }
        catch
        {
            output.Dispose();
            throw;
        }
    }
}
