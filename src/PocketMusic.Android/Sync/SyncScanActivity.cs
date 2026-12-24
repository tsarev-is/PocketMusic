using Android;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Graphics;
using Android.Hardware.Camera2;
using Android.Hardware.Camera2.Params;
using Android.Media;
using Android.OS;
using Android.Runtime;
using Android.Util;
using Android.Views;
using Android.Widget;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PocketMusic.Sync;
using PocketMusic.Texts;

namespace PocketMusic.Android.Sync;

/// <summary>
/// Opens the camera to read the code of a computer.
/// </summary>
internal sealed class AndroidSyncScanner : ISyncScanner
{
    private TaskCompletionSource<(SyncScanEnd End, string? Text)>? _waiting;

    /// <inheritdoc />
    public async Task<(SyncScanEnd End, string? Text)> ScanAsync()
    {
        if (MainActivity.Current is not { } activity)
            return (SyncScanEnd.Failed, null);
        // A second press waits for the same answer; the page is there already, or the system dropped it and it opens again.
        if (_waiting is { } open)
        {
            Open(activity);
            return await open.Task;
        }

        var waiting = _waiting = new(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            Open(activity);
            return await waiting.Task;
        }
        finally
        {
            _waiting = null;
        }
    }

    private static void Open(Activity activity)
    {
        using var intent = new Intent(activity, typeof(SyncScanActivity));
        intent.AddFlags(ActivityFlags.SingleTop);
        activity.StartActivity(intent);
    }

    /// <summary>
    /// Takes the answer of the camera page.
    /// </summary>
    /// <param name="end">
    /// How it ended.
    /// </param>
    /// <param name="text">
    /// The text of the code.
    /// </param>
    internal void Complete(SyncScanEnd end, string? text) => _waiting?.TrySetResult((end, text));
}

/// <summary>
/// The camera with a hint over it. It keeps no picture: each one is looked at in memory and dropped, and the page closes at the first code.
/// </summary>
[Activity(Theme = "@android:style/Theme.DeviceDefault.NoActionBar", Exported = false, ScreenOrientation = ScreenOrientation.Portrait,
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.SmallestScreenSize | ConfigChanges.ScreenLayout | ConfigChanges.UiMode)]
public sealed class SyncScanActivity : Activity, TextureView.ISurfaceTextureListener, ImageReader.IOnImageAvailableListener
{
    private const int PermissionRequest = 7105;
    private const int LongestSide = 1280;

    private readonly CameraCallback _camera;
    private readonly SessionCallback _session;
    private TextureView? _preview;
    private HandlerThread? _thread;
    private Handler? _handler;
    private CameraDevice? _device;
    private CameraCaptureSession? _capture;
    private ImageReader? _reader;
    private Surface? _surface;
    private Size _size = new(LongestSide, 720);
    private SyncScanEnd _end = SyncScanEnd.Closed;
    private string? _text;
    private byte[] _light = [];
    private bool _opening;
    private bool _isTold;
    private volatile bool _isOver;

    /// <summary>
    /// Creates the page.
    /// </summary>
    public SyncScanActivity() => (_camera, _session) = (new(this), new(this));

    private ILogger Logger => MainApplication.Services.GetRequiredService<ILogger<SyncScanActivity>>();

    /// <inheritdoc />
    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        var page = new FrameLayout(this);
        page.SetBackgroundColor(Color.Black);
        _preview = new TextureView(this) { SurfaceTextureListener = this };
        page.AddView(_preview, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));
        var bottom = new LinearLayout(this) { Orientation = global::Android.Widget.Orientation.Vertical };
        bottom.SetBackgroundColor(Color.Argb(0xB0, 0, 0, 0));
        var gap = (int)(16 * Resources!.DisplayMetrics!.Density);
        bottom.SetPadding(gap, gap, gap, gap);
        var hint = new TextView(this) { Text = SyncTexts.ScanHint, Gravity = GravityFlags.Center };
        hint.SetTextColor(Color.White);
        hint.SetTextSize(ComplexUnitType.Sp, 18);
        var close = new Button(this) { Text = SyncTexts.Cancel };
        close.Click += (_, _) => Finish();
        bottom.AddView(hint);
        bottom.AddView(close);
        page.AddView(bottom, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent, GravityFlags.Bottom));
        // The page reaches under the bars of the system.
        bottom.SetOnApplyWindowInsetsListener(new Insets(gap));
        SetContentView(page);
        if (CheckSelfPermission(Manifest.Permission.Camera) != Permission.Granted)
            this.RequestPermissions([Manifest.Permission.Camera], PermissionRequest);
    }

    /// <inheritdoc />
    public override void OnRequestPermissionsResult(int requestCode, string[] permissions, [GeneratedEnum] Permission[] grantResults)
    {
        base.OnRequestPermissionsResult(requestCode, permissions, grantResults);
        if (requestCode != PermissionRequest)
            return;
        if (grantResults.FirstOrDefault(Permission.Denied) == Permission.Granted)
            OpenCamera();
        else
            End(SyncScanEnd.Denied);
    }

    /// <inheritdoc />
    protected override void OnResume()
    {
        base.OnResume();
        _thread = new HandlerThread("sync-scan");
        _thread.Start();
        _handler = new Handler(_thread.Looper!);
        OpenCamera();
    }

    /// <inheritdoc />
    protected override void OnPause()
    {
        CloseCamera();
        _thread?.QuitSafely();
        (_thread, _handler) = (null, null);
        if (IsFinishing)
            Tell();
        base.OnPause();
    }

    /// <inheritdoc />
    protected override void OnDestroy()
    {
        // A page the system makes anew goes on looking for the code.
        if (IsFinishing)
            Tell();
        base.OnDestroy();
    }

    // Once: the system ends the page some time after it is gone, when another one may be open.
    private void Tell()
    {
        if (_isTold)
            return;
        _isTold = true;
        MainApplication.Services.GetRequiredService<AndroidSyncScanner>().Complete(_end, _text);
    }

    private void End(SyncScanEnd end, string? text = null) => RunOnUiThread(() =>
    {
        if (_isOver)
            return;
        _isOver = true;
        (_end, _text) = (end, text);
        Finish();
    });

    private void OpenCamera()
    {
        if (_opening || _handler is not { } handler || _preview is not { IsAvailable: true } preview || CheckSelfPermission(Manifest.Permission.Camera) != Permission.Granted)
            return;
        try
        {
            var manager = (CameraManager)GetSystemService(CameraService)!;
            var cameras = manager.GetCameraIdList().Select(id => (Id: id, Facts: manager.GetCameraCharacteristics(id))).ToList();
            if (cameras.Count == 0)
            {
                End(SyncScanEnd.Failed);
                return;
            }

            var (id, facts) = cameras.Find(c => (c.Facts.Get(CameraCharacteristics.LensFacing!) as Java.Lang.Integer)?.IntValue() == (int)LensFacing.Back) is { Id: not null } back
                ? back : cameras[0];
            var map = (StreamConfigurationMap)facts.Get(CameraCharacteristics.ScalerStreamConfigurationMap!)!;
            _size = map.GetOutputSizes((int)ImageFormatType.Yuv420888)!.Where(s => Math.Max(s.Width, s.Height) <= LongestSide).MaxBy(s => s.Width * s.Height)
                ?? _size;
            _reader = ImageReader.NewInstance(_size.Width, _size.Height, ImageFormatType.Yuv420888, 2);
            _reader.SetOnImageAvailableListener(this, handler);
            preview.SurfaceTexture!.SetDefaultBufferSize(_size.Width, _size.Height);
            Fit();
            _surface = new Surface(preview.SurfaceTexture);
            _opening = true;
            manager.OpenCamera(id, _camera, handler);
        }
        catch (Exception exception) when (exception is Java.Lang.Exception)
        {
            Logger.LogWarning($"The camera did not open ({exception.GetType().Name}).");
            End(SyncScanEnd.Failed);
        }
    }

    private void CloseCamera()
    {
        _opening = false;
        _capture?.Close();
        _device?.Close();
        _reader?.Close();
        _surface?.Release();
        (_capture, _device, _reader, _surface) = (null, null, null, null);
    }

    // The picture of the camera fills the page without being stretched.
    private void Fit()
    {
        if (_preview is not { Width: > 0, Height: > 0 } preview)
            return;
        var turn = (Display?.Rotation ?? SurfaceOrientation.Rotation0) switch
        {
            SurfaceOrientation.Rotation90 => 90, SurfaceOrientation.Rotation180 => 180, SurfaceOrientation.Rotation270 => 270, _ => 0,
        };
        // The texture is turned for the natural position of the phone, where the long side of the picture stands.
        float width = preview.Width, height = preview.Height, across = _size.Height, along = _size.Width;
        var lies = turn is 90 or 270;
        var scale = lies ? Math.Max(width / along, height / across) : Math.Max(width / across, height / along);
        using var matrix = new Matrix();
        matrix.PostScale(across * scale / width, along * scale / height, width / 2, height / 2);
        matrix.PostRotate(-turn, width / 2, height / 2);
        preview.SetTransform(matrix);
    }

    private void Opened(CameraDevice device)
    {
        if (_reader is not { } reader || _surface is not { } surface)
        {
            device.Close();
            return;
        }

        _device = device;
        try
        {
            using var picture = new OutputConfiguration(surface);
            using var frames = new OutputConfiguration(reader.Surface!);
            using var session = new SessionConfiguration((int)SessionType.Regular, [picture, frames], MainExecutor!, _session);
            device.CreateCaptureSession(session);
        }
        catch (Exception exception) when (exception is Java.Lang.Exception)
        {
            Broken();
        }
    }

    private void Configured(CameraCaptureSession session)
    {
        if (_device is not { } device || _surface is not { } surface || _reader is not { } reader)
            return;
        _capture = session;
        try
        {
            using var request = device.CreateCaptureRequest(CameraTemplate.Preview);
            request.AddTarget(surface);
            request.AddTarget(reader.Surface!);
            request.Set(CaptureRequest.ControlAfMode!, Java.Lang.Integer.ValueOf((int)ControlAFMode.ContinuousPicture));
            session.SetRepeatingRequest(request.Build(), null, _handler);
        }
        catch (Exception exception) when (exception is Java.Lang.Exception)
        {
            Broken();
        }
    }

    // The camera that failed may be one that was never taken over: it is closed itself.
    private void Broken(CameraDevice camera)
    {
        camera.Close();
        Broken();
    }

    private void Broken()
    {
        // Leaving the page closes the camera too.
        if (_handler is null)
            return;
        Logger.LogWarning("The camera stopped.");
        End(SyncScanEnd.Failed);
    }

    /// <inheritdoc />
    public void OnImageAvailable(ImageReader? reader)
    {
        try
        {
            using var image = reader?.AcquireLatestImage();
            if (image is null)
                return;
            try
            {
                if (_isOver)
                    return;
                var plane = image.GetPlanes()![0];
                var buffer = plane.Buffer!;
                // The last row may end before its stride.
                var length = plane.RowStride * image.Height;
                if (_light.Length < length)
                    _light = new byte[length];
                buffer.Get(_light, 0, Math.Min(buffer.Remaining(), length));
                if (QrCodes.Read(_light, plane.RowStride, image.Width, image.Height) is { Length: > 0 } text)
                    End(SyncScanEnd.Read, text);
            }
            finally
            {
                image.Close();
            }
        }
        catch (Java.Lang.IllegalStateException)
        {
            // The camera was closed under the picture.
        }
    }

    /// <inheritdoc />
    public void OnSurfaceTextureAvailable(SurfaceTexture surface, int width, int height) => OpenCamera();

    /// <inheritdoc />
    public bool OnSurfaceTextureDestroyed(SurfaceTexture surface) => true;

    /// <inheritdoc />
    public void OnSurfaceTextureSizeChanged(SurfaceTexture surface, int width, int height) => Fit();

    /// <inheritdoc />
    public void OnSurfaceTextureUpdated(SurfaceTexture surface)
    {
    }

    private sealed class CameraCallback(SyncScanActivity page) : CameraDevice.StateCallback
    {
        public override void OnOpened(CameraDevice camera) => page.RunOnUiThread(() => page.Opened(camera));

        public override void OnDisconnected(CameraDevice camera) => page.RunOnUiThread(() => page.Broken(camera));

        public override void OnError(CameraDevice camera, [GeneratedEnum] CameraError error) => page.RunOnUiThread(() => page.Broken(camera));
    }

    private sealed class SessionCallback(SyncScanActivity page) : CameraCaptureSession.StateCallback
    {
        public override void OnConfigured(CameraCaptureSession session) => page.Configured(session);

        public override void OnConfigureFailed(CameraCaptureSession session) => page.Broken();
    }

    private sealed class Insets(int gap) : Java.Lang.Object, View.IOnApplyWindowInsetsListener
    {
        public WindowInsets OnApplyWindowInsets(View v, WindowInsets insets)
        {
            var bars = insets.GetInsets(WindowInsets.Type.SystemBars());
            v.SetPadding(gap + bars.Left, gap, gap + bars.Right, gap + bars.Bottom);
            return insets;
        }
    }
}
