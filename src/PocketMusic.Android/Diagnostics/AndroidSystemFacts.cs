using Android.OS;
using PocketMusic.Core.Platform;

namespace PocketMusic.Android.Diagnostics;

/// <summary>
/// The version of Android, the maker and the model of the phone, and its processor. The name the owner gave the phone is not there.
/// </summary>
internal sealed class AndroidSystemFacts : ISystemFacts
{
    /// <inheritdoc />
    public string Describe() => string.Join('\n', $"Android {Build.VERSION.Release} (API {(int)Build.VERSION.SdkInt})",
        $"{Build.Manufacturer} {Build.Model}".Trim(), Build.SupportedAbis?.FirstOrDefault());
}
