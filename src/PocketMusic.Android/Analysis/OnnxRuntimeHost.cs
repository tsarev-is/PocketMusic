using System.Runtime.InteropServices;
using Microsoft.ML.OnnxRuntime;

namespace PocketMusic.Android.Analysis;

/// <summary>
/// The only door to ONNX Runtime. The official builds send usage events to Microsoft, on Android too; the app sends none, so the door opens only
/// after the switch that keeps the uploader, the events and the device identifier from being created at all.
/// </summary>
/// <remarks>
/// The package also starts the uploader from a content provider before any code of the app runs. AndroidManifest.xml removes that provider, and
/// <c>build/onnxruntime.targets</c> fails the build when it is in the merged manifest. <c>Environment.SetEnvironmentVariable</c> would not do here:
/// .NET keeps its own copy of the environment, and the native library reads the one of the process.
/// </remarks>
internal static partial class OnnxRuntimeHost
{
    /// <summary>
    /// The switch ONNX Runtime reads when it starts.
    /// </summary>
    internal const string TelemetrySwitch = "ORT_DISABLE_TELEMETRY";

    private static readonly Lock Gate = new();
    private static bool s_ready;

    /// <summary>
    /// Starts the runtime without telemetry. Every use of the runtime goes through here first.
    /// </summary>
    internal static void Start()
    {
        lock (Gate)
        {
            if (s_ready) return;
            if (SetVariable(TelemetrySwitch, "1", 1) != 0 || ReadSwitch() != "1")
                throw new InvalidOperationException("The telemetry of ONNX Runtime could not be switched off, so it is not started.");
            OrtEnv.Instance().DisableTelemetryEvents();
            s_ready = true;
        }
    }

    /// <summary>
    /// The value of the switch the native library sees.
    /// </summary>
    internal static string? ReadSwitch() => Marshal.PtrToStringUTF8(GetVariable(TelemetrySwitch));

    [LibraryImport("libc", EntryPoint = "setenv", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int SetVariable(string name, string value, int overwrite);

    [LibraryImport("libc", EntryPoint = "getenv", StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint GetVariable(string name);
}
