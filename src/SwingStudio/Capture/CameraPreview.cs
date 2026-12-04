using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using OpenCvSharp;

namespace SwingStudio.Capture;

public sealed class CameraPreview : IDisposable
{
    private readonly Dispatcher _dispatcher;
    private readonly Action<BitmapSource, int, int, double> _onFrame;
    private readonly Action<string> _onError;
    private readonly Action _onStalled;
    private readonly string _label;
    private readonly SemaphoreSlim _captureGate = new(1, 1);
    private readonly ConcurrentQueue<BaslerSettingsRequest> _baslerRequests = new();
    private Thread? _thread;
    private int _generation;
    private volatile bool _showSettings;
    private volatile bool _isBasler;
    private Action<IReadOnlyDictionary<string, double>>? _onSettingsSaved;
    private double _measuredFps;
    private VideoCapture? _dialogCapture;
    private Mat? _dialogFrame;
    private Action<Mat>? _dialogOnCaptured;
    private int _dialogGeneration;
    private TimerProc? _dialogTimer;
    private nuint _dialogTimerId;
    private bool _dialogErrorLogged;
    private bool _reportedSlow;

    public CameraPreview(string label, Dispatcher dispatcher, Action<BitmapSource, int, int, double> onFrame, Action<string> onError, Action onStalled)
    {
        _label = label;
        _dispatcher = dispatcher;
        _onFrame = onFrame;
        _onError = onError;
        _onStalled = onStalled;
    }

    public void Start(int index, int width, int height, double framesPerSecond, string fourCc, string? devicePath, IReadOnlyDictionary<string, double>? controls, Action<Mat>? onCaptured = null)
    {
        _showSettings = false;
        _reportedSlow = false;
        _isBasler = BaslerCameras.IsBaslerPath(devicePath);
        DrainBaslerRequests();
        var generation = Interlocked.Increment(ref _generation);
        var thread = new Thread(() => CaptureLoop(index, width, height, framesPerSecond, fourCc, devicePath, controls, onCaptured, generation))
        {
            IsBackground = true,
            Name = _isBasler ? "BaslerCameraPreview" : "CameraPreview",
            Priority = ThreadPriority.AboveNormal
        };
        thread.SetApartmentState(ApartmentState.STA);
        _thread = thread;
        thread.Start();
    }

    public Task<BaslerCameraSettingsSnapshot> RequestBaslerSettingsAsync(BaslerCameraSettingsPatch? patch = null)
    {
        if (!_isBasler || _thread is not { IsAlive: true })
        {
            return Task.FromException<BaslerCameraSettingsSnapshot>(new InvalidOperationException("The Basler camera is not open."));
        }

        var request = new BaslerSettingsRequest { Patch = patch };
        _baslerRequests.Enqueue(request);
        return request.Completion.Task;
    }

    private void DrainBaslerRequests()
    {
        while (_baslerRequests.TryDequeue(out var pending))
        {
            pending.Completion.TrySetCanceled();
        }
    }

    public bool RequestSettings(Action<IReadOnlyDictionary<string, double>> onSaved)
    {
        if (_thread is not { IsAlive: true })
        {
            return false;
        }

        _onSettingsSaved = onSaved;
        _showSettings = true;
        return true;
    }

    public void BeginStop()
    {
        Interlocked.Increment(ref _generation);
    }

    public bool Stop()
    {
        Interlocked.Increment(ref _generation);
        var thread = _thread;
        if (thread is null)
        {
            return true;
        }

        if (thread.Join(TimeSpan.FromSeconds(2)))
        {
            if (ReferenceEquals(_thread, thread))
            {
                _thread = null;
            }

            return true;
        }

        Log.Warn($"{_label} capture did not stop within 2 s; the camera may still be open.");
        return false;
    }

    public void Dispose() => Stop();

    private bool IsCurrent(int generation) => generation == Volatile.Read(ref _generation);

    private bool AcquireCaptureGate(int generation)
    {
        if (_captureGate.Wait(0))
        {
            return IsCurrent(generation);
        }

        Log.Info($"{_label} waiting for previous capture to finish before reopening.");
        var waitClock = Stopwatch.StartNew();
        while (waitClock.Elapsed < TimeSpan.FromSeconds(15))
        {
            if (!IsCurrent(generation))
            {
                return false;
            }

            if (_captureGate.Wait(200))
            {
                if (!IsCurrent(generation))
                {
                    _captureGate.Release();
                    return false;
                }

                return true;
            }
        }

        Log.Error($"{_label} previous capture did not stop within 15 s; skipping reopen to avoid a driver conflict.");
        ReportError(generation, "The camera stopped responding. Reconnect it or restart SwingStudio.");
        return false;
    }

    private void CaptureLoop(int index, int width, int height, double framesPerSecond, string fourCc, string? devicePath, IReadOnlyDictionary<string, double>? controls, Action<Mat>? onCaptured, int generation)
    {
        if (!AcquireCaptureGate(generation))
        {
            return;
        }

        try
        {
            if (IsCurrent(generation))
            {
                if (BaslerCameras.IsBaslerPath(devicePath))
                {
                    ReadBaslerFrames(devicePath!, controls, onCaptured, generation);
                }
                else
                {
                    ReadFrames(index, width, height, framesPerSecond, fourCc, devicePath, controls, onCaptured, generation);
                }
            }
        }
        catch (Exception ex)
        {
            Log.Error($"{_label} capture stopped with an error.", ex);
            ReportError(generation, ex.Message);
        }
        finally
        {
            DrainBaslerRequests();
            _captureGate.Release();
        }
    }

    private void ReadBaslerFrames(string devicePath, IReadOnlyDictionary<string, double>? controls, Action<Mat>? onCaptured, int generation)
    {
        using var previewGray = new Mat();
        using var previewLook = new Mat();
        using var previewDone = new ManualResetEventSlim(true);
        var previewBusy = 0;

        try
        {
            BaslerCameras.RunCaptureLoop(
                _label,
                devicePath,
                controls,
                () => IsCurrent(generation),
                onCaptured,
                (monoMat, fps) =>
                {
                    if (Interlocked.CompareExchange(ref previewBusy, 1, 0) != 0)
                    {
                        return;
                    }

                    monoMat.CopyTo(previewGray);
                    var frameWidth = monoMat.Width;
                    var frameHeight = monoMat.Height;
                    previewDone.Reset();
                    ThreadPool.QueueUserWorkItem(_ =>
                    {
                        try
                        {
                            if (!IsCurrent(generation))
                            {
                                return;
                            }

                            // Basler uses 12-bit hardware Gamma on the sensor; skip ELP MJPG black-floor clipping & sharpening.
                            var bitmap = ToBitmap(previewGray, PixelFormats.Gray8);
                            _dispatcher.BeginInvoke(() =>
                            {
                                if (IsCurrent(generation))
                                {
                                    _onFrame(bitmap, frameWidth, frameHeight, fps);
                                }
                            });
                        }
                        catch (Exception ex)
                        {
                            Log.Warn($"{_label} preview frame update failed.", ex);
                        }
                        finally
                        {
                            Volatile.Write(ref previewBusy, 0);
                            previewDone.Set();
                        }
                    });
                },
                fps => _measuredFps = fps,
                message => ReportError(generation, message),
                () => _dispatcher.BeginInvoke(() =>
                {
                    if (IsCurrent(generation))
                    {
                        _onStalled();
                    }
                }),
                () => _baslerRequests.TryDequeue(out var req) ? req : null);
        }
        finally
        {
            previewDone.Wait();
        }
    }

    private void ReadFrames(int index, int width, int height, double framesPerSecond, string fourCc, string? devicePath, IReadOnlyDictionary<string, double>? controls, Action<Mat>? onCaptured, int generation)
    {
        using var capture = new VideoCapture(index, VideoCaptureAPIs.DSHOW);
        if (!capture.IsOpened())
        {
            Log.Error($"{_label} did not open (DirectShow index {index}).");
            ReportError(generation, "The camera did not open.");
            return;
        }

        // DirectShow drops back to the default FourCC whenever width, height, or fps is set, so FourCC goes last.
        capture.Set(VideoCaptureProperties.FrameWidth, width);
        capture.Set(VideoCaptureProperties.FrameHeight, height);
        capture.Set(VideoCaptureProperties.Fps, framesPerSecond);
        capture.Set(VideoCaptureProperties.FourCC, FourCC.FromString(fourCc));
        capture.Set(VideoCaptureProperties.BufferSize, 1);
        capture.Set(VideoCaptureProperties.ConvertRgb, 1);
        if (controls is not null)
        {
            CameraControlStore.Apply(capture, devicePath, controls);
        }

        using var frame = new Mat();
        using var previewGray = new Mat();
        using var previewLook = new Mat();
        using var previewDone = new ManualResetEventSlim(true);
        var previewBusy = 0;
        var appliedAfterFrame = false;
        var clock = Stopwatch.StartNew();
        var paintClock = Stopwatch.StartNew();
        var frames = 0;
        var measuredFps = 0d;
        var firstFrameLogged = false;
        var loggedFps = 0d;
        var fpsLogClock = Stopwatch.StartNew();
        var startupClock = Stopwatch.StartNew();
        var slowSeconds = 0;
        var timerRaised = TimeBeginPeriod(1) == 0;
        try
        {
            while (IsCurrent(generation))
            {
                if (_showSettings)
                {
                    _showSettings = false;
                    ShowSettingsDialog(capture, onCaptured, generation);
                    WaitForSettingsDialog(capture, frame, onCaptured, generation);
                    if (!IsCurrent(generation))
                    {
                        break;
                    }

                    var saved = CameraControlStore.Read(capture, devicePath);
                    var callback = _onSettingsSaved;
                    appliedAfterFrame = true;
                    clock.Restart();
                    fpsLogClock.Restart();
                    frames = 0;
                    slowSeconds = 0;
                    _dispatcher.BeginInvoke(() =>
                    {
                        if (IsCurrent(generation))
                        {
                            callback?.Invoke(saved);
                        }
                    });
                }

                if (!capture.Read(frame) || frame.Empty())
                {
                    continue;
                }

                if (!IsCurrent(generation))
                {
                    break;
                }

                onCaptured?.Invoke(frame);

                if (!firstFrameLogged)
                {
                    firstFrameLogged = true;
                    Log.Info($"{_label} first frame {frame.Width}x{frame.Height}, {frame.Channels()} channel(s); driver reports {capture.Get(VideoCaptureProperties.Fps):0.##} fps, FourCC {FourCcText(capture.Get(VideoCaptureProperties.FourCC))}.");
                    clock.Restart();
                    startupClock.Restart();
                    frames = 0;
                }

                if (!appliedAfterFrame && controls is not null)
                {
                    CameraControlStore.Apply(capture, devicePath, controls);
                    appliedAfterFrame = true;
                }

                frames++;
                if (clock.ElapsedMilliseconds >= 1000)
                {
                    measuredFps = frames * 1000d / clock.ElapsedMilliseconds;
                    _measuredFps = measuredFps;
                    frames = 0;
                    clock.Restart();

                    if (measuredFps < 3)
                    {
                        slowSeconds++;
                    }
                    else
                    {
                        slowSeconds = 0;
                        if (measuredFps >= 10)
                        {
                            _reportedSlow = false;
                        }
                    }

                    // Allow 8 seconds of warmup after the first frame before flagging as stalled,
                    // and require at least 5 consecutive slow seconds under 3 fps so brief USB/system dips self-recover.
                    if (firstFrameLogged && startupClock.ElapsedMilliseconds >= 8000 && slowSeconds >= 5 && !_reportedSlow && !_showSettings)
                    {
                        _reportedSlow = true;
                        Log.Warn($"{_label} is only delivering {measuredFps:0.0} fps.");
                        _dispatcher.BeginInvoke(() =>
                        {
                            if (IsCurrent(generation))
                            {
                                _onStalled();
                            }
                        });
                    }

                    if (loggedFps <= 0 || (Math.Abs(measuredFps - loggedFps) > loggedFps * 0.25 && fpsLogClock.Elapsed > TimeSpan.FromSeconds(10)))
                    {
                        Log.Info($"{_label} measured {measuredFps:0.0} fps (requested {framesPerSecond:0.##}).");
                        loggedFps = measuredFps;
                        fpsLogClock.Restart();
                    }
                }

                if (paintClock.ElapsedMilliseconds < 33 || Interlocked.CompareExchange(ref previewBusy, 1, 0) != 0)
                {
                    continue;
                }

                paintClock.Restart();
                if (frame.Channels() == 1)
                {
                    frame.CopyTo(previewGray);
                }
                else
                {
                    Cv2.CvtColor(frame, previewGray, frame.Channels() == 4 ? ColorConversionCodes.BGRA2GRAY : ColorConversionCodes.BGR2GRAY);
                }

                var frameWidth = frame.Width;
                var frameHeight = frame.Height;
                var fps = measuredFps;
                previewDone.Reset();
                ThreadPool.QueueUserWorkItem(_ =>
                {
                    try
                    {
                        if (!IsCurrent(generation))
                        {
                            return;
                        }

                        FrameLook.ApplyGray(previewGray, previewLook);
                        var bitmap = ToBitmap(previewLook, PixelFormats.Gray8);
                        _dispatcher.BeginInvoke(() =>
                        {
                            if (IsCurrent(generation))
                            {
                                _onFrame(bitmap, frameWidth, frameHeight, fps);
                            }
                        });
                    }
                    catch (Exception ex)
                    {
                        Log.Warn($"{_label} preview frame update failed.", ex);
                    }
                    finally
                    {
                        Volatile.Write(ref previewBusy, 0);
                        previewDone.Set();
                    }
                });
            }
        }
        finally
        {
            previewDone.Wait();
            if (timerRaised)
            {
                TimeEndPeriod(1);
            }
        }
    }

    private void PublishFrame(VideoCapture? capture, Mat? frame, Action<Mat>? onCaptured, int generation)
    {
        if (capture is null || frame is null || !IsCurrent(generation))
        {
            return;
        }

        try
        {
            if (!capture.Read(frame) || frame.Empty() || !IsCurrent(generation))
            {
                return;
            }

            onCaptured?.Invoke(frame);
            var bitmap = CopyFrame(frame);
            var width = frame.Width;
            var height = frame.Height;
            var fps = _measuredFps;
            _dispatcher.BeginInvoke(() =>
            {
                if (IsCurrent(generation))
                {
                    _onFrame(bitmap, width, height, fps);
                }
            });
        }
        catch (ObjectDisposedException)
        {
        }
    }

    internal static BitmapSource CopyFrame(Mat frame, bool enhance = true)
    {
        if (enhance)
        {
            using var look = FrameLook.ApplyGrayFast(frame);
            return ToBitmap(look, PixelFormats.Gray8);
        }

        var format = frame.Channels() switch
        {
            1 => PixelFormats.Gray8,
            4 => PixelFormats.Bgra32,
            _ => PixelFormats.Bgr24
        };
        return ToBitmap(frame, format);
    }

    private static BitmapSource ToBitmap(Mat frame, PixelFormat format)
    {
        var stride = (int)frame.Step();
        var bitmap = BitmapSource.Create(frame.Width, frame.Height, 96, 96, format, null, frame.Data, stride * frame.Height, stride);
        bitmap.Freeze();
        return bitmap;
    }

    private void ShowSettingsDialog(VideoCapture capture, Action<Mat>? onCaptured, int generation)
    {
        _dialogCapture = capture;
        _dialogFrame = new Mat();
        _dialogOnCaptured = onCaptured;
        _dialogGeneration = generation;
        _dialogTimer = OnDialogTimer;
        _dialogErrorLogged = false;
        _dialogTimerId = SetTimer(IntPtr.Zero, 0, 33, _dialogTimer);
        try
        {
            capture.Set(VideoCaptureProperties.Settings, 1);
        }
        finally
        {
            if (_dialogTimerId != 0)
            {
                KillTimer(IntPtr.Zero, _dialogTimerId);
                _dialogTimerId = 0;
            }

            _dialogFrame.Dispose();
            _dialogFrame = null;
            _dialogCapture = null;
            _dialogOnCaptured = null;
            _dialogTimer = null;
        }
    }

    private void OnDialogTimer(IntPtr hwnd, uint msg, nuint idEvent, uint time)
    {
        try
        {
            PublishFrame(_dialogCapture, _dialogFrame, _dialogOnCaptured, _dialogGeneration);
        }
        catch (Exception ex)
        {
            if (!_dialogErrorLogged)
            {
                _dialogErrorLogged = true;
                Log.Warn($"{_label} frame update failed while the settings dialog was open.", ex);
            }
        }
    }

    private static string FourCcText(double value)
    {
        var code = (int)value;
        if (code <= 0)
        {
            return "unknown";
        }

        var chars = new[] { (char)(code & 0xFF), (char)((code >> 8) & 0xFF), (char)((code >> 16) & 0xFF), (char)((code >> 24) & 0xFF) };
        return chars.All(c => c >= 32 && c < 127) ? new string(chars) : code.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    private void WaitForSettingsDialog(VideoCapture capture, Mat frame, Action<Mat>? onCaptured, int generation)
    {
        var started = Stopwatch.StartNew();
        while (IsCurrent(generation) && started.Elapsed < TimeSpan.FromMilliseconds(600))
        {
            if (SettingsDialogOpen())
            {
                while (IsCurrent(generation) && SettingsDialogOpen())
                {
                    PublishFrame(capture, frame, onCaptured, generation);
                    Thread.Sleep(33);
                }

                break;
            }

            Thread.Sleep(50);
        }

        if (!IsCurrent(generation))
        {
            CloseSettingsDialogs();
        }
    }

    private static bool SettingsDialogOpen()
    {
        var open = false;
        var processId = (uint)Environment.ProcessId;
        EnumWindows((hwnd, _) =>
        {
            GetWindowThreadProcessId(hwnd, out var windowProcessId);
            if (windowProcessId != processId || !IsWindowVisible(hwnd))
            {
                return true;
            }

            var title = new StringBuilder(256);
            GetWindowText(hwnd, title, title.Capacity);
            if (title.ToString().Contains("Properties", StringComparison.OrdinalIgnoreCase))
            {
                open = true;
            }

            return true;
        }, IntPtr.Zero);
        return open;
    }

    private static void CloseSettingsDialogs()
    {
        var processId = (uint)Environment.ProcessId;
        EnumWindows((hwnd, _) =>
        {
            GetWindowThreadProcessId(hwnd, out var windowProcessId);
            if (windowProcessId == processId && IsWindowVisible(hwnd))
            {
                var title = new StringBuilder(256);
                GetWindowText(hwnd, title, title.Capacity);
                if (title.ToString().Contains("Properties", StringComparison.OrdinalIgnoreCase))
                {
                    PostMessage(hwnd, 0x0010, IntPtr.Zero, IntPtr.Zero);
                }
            }

            return true;
        }, IntPtr.Zero);
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate void TimerProc(IntPtr hwnd, uint msg, nuint idEvent, uint time);

    private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern nuint SetTimer(IntPtr hwnd, nuint eventId, uint elapsed, TimerProc callback);

    [DllImport("user32.dll")]
    private static extern bool KillTimer(IntPtr hwnd, nuint eventId);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hwnd, StringBuilder text, int count);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);

    [DllImport("winmm.dll", EntryPoint = "timeBeginPeriod")]
    private static extern uint TimeBeginPeriod(uint period);

    [DllImport("winmm.dll", EntryPoint = "timeEndPeriod")]
    private static extern uint TimeEndPeriod(uint period);

    private void ReportError(int generation, string message)
    {
        _dispatcher.BeginInvoke(() =>
        {
            if (generation == Volatile.Read(ref _generation))
            {
                _onError(message);
            }
        });
    }
}
