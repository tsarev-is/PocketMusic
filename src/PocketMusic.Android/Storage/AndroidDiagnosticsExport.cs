using Android.Content;
using PocketMusic.Core.Platform;

namespace PocketMusic.Android.Storage;

/// <summary>
/// Shares the diagnostics text through the system share sheet. The full export of the settings replaces it.
/// </summary>
internal sealed class AndroidDiagnosticsExport : IDiagnosticsExport
{
    private readonly Context _context;

    public AndroidDiagnosticsExport(Context context)
    {
        _context = context;
    }

    /// <inheritdoc />
    public void Export(string report)
    {
        var send = new Intent(Intent.ActionSend);
        send.SetType("text/plain");
        send.PutExtra(Intent.ExtraText, report);
        var chooser = Intent.CreateChooser(send, (string?)null)!;
        chooser.AddFlags(ActivityFlags.NewTask);
        _context.StartActivity(chooser);
    }
}
