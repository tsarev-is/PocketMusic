using Android.Content;
using Android.OS;
using Android.Provider;
using PocketMusic.Core.Library.Import;
using PocketMusic.Core.Platform;
using Uri = Android.Net.Uri;

namespace PocketMusic.Android.Import;

/// <summary>
/// Discovers primary-volume audio and presents owner-initiated permission and deletion requests.
/// </summary>
internal sealed class AndroidPhoneMusic(Context context, IStorageAccess storage) : IPhoneMusic
{
    internal const int ReadRequest = 5102;
    internal const int DeleteRequest = 5103;
    private readonly SemaphoreSlim _dialog = new(1);
    private readonly PhoneMusicPrompt<MainActivity> _prompt = new();
    private static Uri Audio => MediaStore.Audio.Media.GetContentUri("external_primary")!;

    /// <inheritdoc />
    public async Task<bool> RequestReadAsync() => storage.HasAudioPermission ||
        await AskAsync(ReadRequest, activity => activity.RequestPermissions([global::Android.Manifest.Permission.ReadMediaAudio], ReadRequest)) == true;

    /// <inheritdoc />
    public IReadOnlyList<FoundFile> Query(CancellationToken token) =>
        Rows(token).Select(row => new FoundFile(row.Path, row.Size)).ToList();

    private List<(string Path, long Size, long Id)> Rows(CancellationToken token)
    {
        using var args = new Bundle();
        args.PutInt(MediaStore.QueryArgMatchPending, (int)MediaStoreMatchBehavior.Include);
        args.PutString(ContentResolver.QueryArgSqlSelection, "relative_path NOT LIKE ? AND relative_path NOT LIKE ?");
        args.PutStringArray(ContentResolver.QueryArgSqlSelectionArgs, ["Music/PocketMusic/%", "Android/%"]);
        using var rows = context.ContentResolver!.Query(Audio, ["relative_path", "_display_name", "_size", "_id"], args, null)
            ?? throw new IOException("MediaStore did not return the audio index.");
        try
        {
            var root = Path.GetDirectoryName(Path.GetDirectoryName(storage.CollectionRoot))!;
            var result = new List<(string, long, long)>();
            while (rows.MoveToNext())
            {
                token.ThrowIfCancellationRequested();
                var folder = rows.GetString(0);
                var name = rows.GetString(1);
                if (folder is null || name is null || Path.GetFileName(name) != name || Path.IsPathRooted(folder) || folder.Split('/').Contains("..")) continue;
                result.Add((Path.Combine(root, folder, name), rows.GetLong(2), rows.GetLong(3)));
            }
            return result;
        }
        finally
        {
            rows.Close();
        }
    }

    /// <inheritdoc />
    public async Task<IReadOnlySet<string>?> DeleteAsync(IReadOnlyList<string> paths)
    {
        if (MainActivity.Current is not { IsResumed: true }) return null;
        if (!storage.HasAudioPermission) return paths.ToHashSet(StringComparer.Ordinal);
        return await PhoneMusicDeletion.RequestAsync(paths, Rows(CancellationToken.None).Select(row => (row.Path, row.Id)), async ids =>
        {
            using var request = MediaStore.CreateDeleteRequest(context.ContentResolver!,
                ids.Select(id => ContentUris.WithAppendedId(Audio, id)!).ToList());
            return await AskAsync(DeleteRequest, activity => activity.StartIntentSenderForResult(request.IntentSender, DeleteRequest, null, 0, 0, 0));
        });
    }

    private async Task<bool?> AskAsync(int request, Action<MainActivity> show)
    {
        await _dialog.WaitAsync().ConfigureAwait(false);
        try
        {
            if (MainActivity.Current is not { } activity) return null;
            var answer = new TaskCompletionSource<bool?>(TaskCreationOptions.RunContinuationsAsynchronously);
            activity.RunOnUiThread(() => _prompt.Show(activity, request, activity == MainActivity.Current && activity.IsResumed,
                answer, () => show(activity)));
            return await answer.Task.ConfigureAwait(false);
        }
        finally
        {
            _dialog.Release();
        }
    }

    internal void Complete(MainActivity owner, int request, bool granted) => _prompt.Complete(owner, request, granted);

    internal void Destroy(MainActivity owner) => _prompt.Destroy(owner);
}
