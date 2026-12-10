using Android.Content;
using Android.Provider;
using PocketMusic.Core.Library.Import;

namespace PocketMusic.Android.Import;

/// <summary>
/// Reads the files of a «Поделиться» or «Открыть с помощью» intent.
/// </summary>
public static class ImportIntentReader
{
    /// <summary>
    /// The addresses an intent offers: <c>EXTRA_STREAM</c>, the clip data, then the data address. Nothing is asked of any content
    /// provider here, so this is safe on the main thread; the names and sizes come from <see cref="Describe"/> on a worker.
    /// </summary>
    /// <param name="intent">
    /// The intent that started or came to the activity.
    /// </param>
    /// <returns>
    /// The addresses, without repeats.
    /// </returns>
    public static IReadOnlyList<global::Android.Net.Uri> Read(Intent? intent)
    {
        if (intent?.Action is not (Intent.ActionSend or Intent.ActionSendMultiple or Intent.ActionView))
        {
            return [];
        }

        var uris = new List<global::Android.Net.Uri>();
        if (intent.Action == Intent.ActionSend)
        {
            Add(uris, intent.GetParcelableExtra(Intent.ExtraStream, Java.Lang.Class.FromType(typeof(global::Android.Net.Uri))) as global::Android.Net.Uri);
        }
        else if (intent.Action == Intent.ActionSendMultiple)
        {
            var list = intent.GetParcelableArrayListExtra(Intent.ExtraStream, Java.Lang.Class.FromType(typeof(global::Android.Net.Uri)));
            if (list != null)
            {
                foreach (var item in list)
                {
                    Add(uris, item as global::Android.Net.Uri);
                }
            }
        }

        if (intent.ClipData is { } clip)
        {
            for (var i = 0; i < clip.ItemCount; i++)
            {
                Add(uris, clip.GetItemAt(i)?.Uri);
            }
        }

        Add(uris, intent.Data);
        return uris
            .GroupBy(u => u.ToString(), StringComparer.Ordinal)
            .Select(g => g.First())
            .ToList();
    }

    private static void Add(List<global::Android.Net.Uri> uris, global::Android.Net.Uri? uri)
    {
        if (uri != null)
        {
            uris.Add(uri);
        }
    }

    /// <summary>
    /// Name and size from the sender's content provider; the last segment of the address when it looks like a file name, otherwise an empty name.
    /// </summary>
    /// <param name="context">
    /// Context for the query.
    /// </param>
    /// <param name="uri">
    /// The address.
    /// </param>
    /// <returns>
    /// The file.
    /// </returns>
    public static ImportSource Describe(Context context, global::Android.Net.Uri uri)
    {
        string? name = null;
        long size = -1;
        try
        {
            using var cursor = context.ContentResolver?.Query(uri, [IOpenableColumns.DisplayName, IOpenableColumns.Size], null, null, null);
            try
            {
                if (cursor != null && cursor.MoveToFirst())
                {
                    var nameColumn = cursor.GetColumnIndex(IOpenableColumns.DisplayName);
                    var sizeColumn = cursor.GetColumnIndex(IOpenableColumns.Size);
                    name = nameColumn >= 0 && !cursor.IsNull(nameColumn) ? cursor.GetString(nameColumn) : null;
                    size = sizeColumn >= 0 && !cursor.IsNull(sizeColumn) ? cursor.GetLong(sizeColumn) : -1;
                }
            }
            finally
            {
                cursor?.Close();
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // The provider does not say, or fails: this file goes on with the name of its address, the others are not touched. The
            // copy will show whether the data can be read at all.
        }

        // A last segment that is only a number (a MediaStore id) is not a name: the file is left nameless and the screens say so.
        var segment = uri.LastPathSegment;
        name = string.IsNullOrWhiteSpace(name) ? segment is not null && System.IO.Path.HasExtension(segment) ? segment : string.Empty : name;
        return new ImportSource(uri.ToString() ?? string.Empty, name, size >= 0 ? size : null);
    }
}
