#if DEBUG
using Avalonia.Controls;
using PocketMusic.Core.Platform;
using PocketMusic.Resources;

namespace PocketMusic.Views;

/// <summary>
/// Exercises the real host services on device before the account and diagnostic settings screens are available.
/// Only an opaque reference and a debugger-supplied diagnostic sample live in the private fixture directory.
/// </summary>
internal sealed class PrivacyDeviceCheckView : StackPanel
{
    internal PrivacyDeviceCheckView(ISecretStore secrets, IDiagnosticsExport diagnostics, IAppDirectories directories)
    {
        var directory = Path.Combine(directories.NoBackupDirectory, "privacy-check");
        Directory.CreateDirectory(directory);
        var referenceFile = Path.Combine(directory, "reference");
        var state = new TextBlock();
        void Refresh()
        {
            var reference = File.Exists(referenceFile) ? File.ReadAllText(referenceFile) : null;
            state.Text = secrets.GetState(reference) switch
            {
                SourceSignInState.Ready => Strings.PrivacyFixtureReady,
                SourceSignInState.NeedsSignIn => Strings.PrivacyNeedsSignIn,
                _ => Strings.PrivacyFixtureEmpty,
            };
        }

        Refresh();
        var save = new Button { Content = Strings.PrivacyFixtureSave, MinHeight = 48 };
        save.Click += (_, _) =>
        {
            File.WriteAllText(referenceFile, secrets.Save("t18-fixture-credential"));
            Refresh();
        };
        Children.Add(state);
        Children.Add(save);
        var sample = Path.Combine(directory, "report.txt");
        if (File.Exists(sample))
        {
            var export = new Button { Content = Strings.PrivacyFixtureExport, MinHeight = 48 };
            export.Click += (_, _) => diagnostics.Export(File.ReadAllText(sample));
            Children.Add(export);
        }
    }
}
#endif
