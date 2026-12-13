using Android.Content;
using PocketMusic.Core.Platform;

namespace PocketMusic.Android.DesignSystem;

internal sealed class AndroidSettings(Context context) : IAppSettings
{
    private readonly ISharedPreferences prefs = context.GetSharedPreferences("appearance", FileCreationMode.Private)!;
    public string? Get(string key) => prefs.GetString(key, null);
    public void Set(string key, string value)
    {
        using var editor = prefs.Edit();
        editor!.PutString(key, value);
        editor.Apply();
    }
}
