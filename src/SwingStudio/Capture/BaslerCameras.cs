using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Basler.Pylon;
using OpenCvSharp;

namespace SwingStudio.Capture;

public sealed record BaslerCameraSettingsSnapshot(
    int SensorWidth,
    int SensorHeight,
    int MinWidth,
    int MinHeight,
    int WidthInc,
    int HeightInc,
    int OffsetXInc,
    int OffsetYInc,
    int Width,
    int Height,
    int OffsetX,
    int OffsetY,
    double MinExposureUs,
    double MaxExposureUs,
    double ExposureUs,
    double MinGainDb,
    double MaxGainDb,
    double GainDb,
    bool CanGamma,
    double MinGamma,
    double MaxGamma,
    double Gamma,
    bool CanBinning,
    bool CanSumBinning,
    int Binning,
    bool BinningSum,
    bool CanReverseX,
    bool ReverseX,
    bool CanReverseY,
    bool ReverseY,
    double ResultingFrameRate);

public sealed record BaslerCameraSettingsPatch(
    int Width,
    int Height,
    int OffsetX,
    int OffsetY,
    double ExposureUs,
    double GainDb,
    double Gamma,
    int Binning,
    bool BinningSum,
    bool ReverseX,
    bool ReverseY);

/// <summary>Basler pylon USB3 Vision discovery and native Mono8 capture helpers (gracefully no-ops if pylon runtime is absent).</summary>
public static class BaslerCameras
{
    public const string PathPrefix = "basler://";

    private static int _missingRuntimeLogged;

    public static bool IsBaslerPath(string? devicePath) =>
        !string.IsNullOrEmpty(devicePath) && devicePath.StartsWith(PathPrefix, StringComparison.OrdinalIgnoreCase);

    public static string? SerialFromPath(string? devicePath) =>
        IsBaslerPath(devicePath) ? devicePath![PathPrefix.Length..].Trim() : null;

    public static IReadOnlyList<CameraDevice> Enumerate()
    {
        try
        {
            return EnumerateCore();
        }
        catch (Exception ex) when (ex is DllNotFoundException or TypeInitializationException or BadImageFormatException or FileNotFoundException)
        {
            if (Interlocked.Exchange(ref _missingRuntimeLogged, 1) == 0)
            {
                Log.Info($"Basler pylon runtime not available ({ex.GetType().Name}); skipping Basler camera enumeration.");
            }

            return [];
        }
        catch (Exception ex)
        {
            Log.Warn("Basler camera enumeration failed.", ex);
            return [];
        }
    }

    private static List<CameraDevice> EnumerateCore()
    {
        var list = new List<CameraDevice>();
        var infos = CameraFinder.Enumerate();
        foreach (var info in infos)
        {
            var serial = info.ContainsKey(CameraInfoKey.SerialNumber) ? info[CameraInfoKey.SerialNumber] : "";
            if (string.IsNullOrWhiteSpace(serial))
            {
                continue;
            }

            var model = info.ContainsKey(CameraInfoKey.ModelName) ? info[CameraInfoKey.ModelName] ?? "Basler Camera" : "Basler Camera";
            var name = model.StartsWith("Basler", StringComparison.OrdinalIgnoreCase) ? model : $"Basler {model}";
            list.Add(new CameraDevice(-1, name, PathPrefix + serial, Backend: CameraBackend.Basler));
        }

        return list;
    }

    public static Dictionary<string, double> ToControlDictionary(BaslerCameraSettingsPatch patch) => new()
    {
        ["Binning"] = patch.Binning,
        ["BinningSum"] = patch.BinningSum ? 1 : 0,
        ["RoiWidth"] = patch.Width,
        ["RoiHeight"] = patch.Height,
        ["RoiOffsetX"] = patch.OffsetX,
        ["RoiOffsetY"] = patch.OffsetY,
        ["ExposureUs"] = Math.Round(patch.ExposureUs, 1),
        ["GainDb"] = Math.Round(patch.GainDb, 2),
        ["Gamma"] = Math.Round(patch.Gamma, 2),
        ["ReverseX"] = patch.ReverseX ? 1 : 0,
        ["ReverseY"] = patch.ReverseY ? 1 : 0
    };

    public static void RunCaptureLoop(
        string label,
        string devicePath,
        IReadOnlyDictionary<string, double>? initialControls,
        Func<bool> isCurrent,
        Action<Mat>? onCaptured,
        Action<Mat, double> onPreviewFrame,
        Action<double> onMeasuredFps,
        Action<string> onError,
        Action onStalled,
        Func<BaslerSettingsRequest?> dequeueSettingsRequest)
    {
        var serial = SerialFromPath(devicePath);
        if (string.IsNullOrEmpty(serial))
        {
            onError("Invalid Basler camera path.");
            return;
        }

        Camera? camera = null;
        try
        {
            camera = OpenBySerial(serial);
            if (camera is null)
            {
                Log.Error($"{label} Basler camera {serial} was not found.");
                onError("Basler camera was not found.");
                return;
            }

            ConfigureInitial(camera, label, initialControls);
            var grabber = camera.StreamGrabber ?? throw new InvalidOperationException("Basler camera has no stream grabber.");
            grabber.Start(GrabStrategy.OneByOne, GrabLoop.ProvidedByUser);

            using var monoMat = new Mat();
            var clock = Stopwatch.StartNew();
            var paintClock = Stopwatch.StartNew();
            var startupClock = Stopwatch.StartNew();
            var fpsLogClock = Stopwatch.StartNew();
            var frames = 0;
            var measuredFps = 0d;
            var loggedFps = 0d;
            var firstFrameLogged = false;
            var slowSeconds = 0;
            var reportedSlow = false;

            while (isCurrent())
            {
                if (dequeueSettingsRequest() is { } request)
                {
                    HandleSettingsRequest(camera, label, request);
                    if (!isCurrent())
                    {
                        break;
                    }
                }

                IGrabResult? result = null;
                try
                {
                    result = camera.StreamGrabber.RetrieveResult(250, TimeoutHandling.Return);
                }
                catch (Exception ex) when (isCurrent())
                {
                    if (!camera.IsConnected || ex.Message.Contains("removed", StringComparison.OrdinalIgnoreCase))
                    {
                        Log.Warn($"{label} Basler camera was disconnected: {ex.Message}");
                        onError("Basler camera was disconnected.");
                        break;
                    }

                    Log.Warn($"{label} Basler grab exception: {ex.Message}");
                    continue;
                }

                if (result is null)
                {
                    continue;
                }

                using (result)
                {
                    if (!result.GrabSucceeded)
                    {
                        Log.Warn($"{label} Basler grab failed: {result.ErrorCode} {result.ErrorDescription}");
                        continue;
                    }

                    if (!isCurrent())
                    {
                        break;
                    }

                    if (result.PixelData is not byte[] pixels)
                    {
                        continue;
                    }

                    var width = result.Width;
                    var height = result.Height;
                    var padX = result.PaddingX;
                    CopyMono8(pixels, width, height, padX, monoMat);

                    onCaptured?.Invoke(monoMat);

                    if (!firstFrameLogged)
                    {
                        firstFrameLogged = true;
                        var reported = ReadResultingFps(camera);
                        Cv2.MinMaxLoc(monoMat, out double minVal, out double maxVal);
                        var meanVal = Cv2.Mean(monoMat).Val0;
                        Log.Info($"{label} Basler first frame {width}x{height} {result.PixelTypeValue}; luma min={minVal:0} mean={meanVal:0.0} max={maxVal:0}; camera reports {reported:0.##} fps.");
                        clock.Restart();
                        startupClock.Restart();
                        frames = 0;
                    }

                    frames++;
                    if (clock.ElapsedMilliseconds >= 1000)
                    {
                        measuredFps = frames * 1000d / clock.ElapsedMilliseconds;
                        onMeasuredFps(measuredFps);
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
                                reportedSlow = false;
                            }
                        }

                        if (firstFrameLogged && startupClock.ElapsedMilliseconds >= 8000 && slowSeconds >= 5 && !reportedSlow)
                        {
                            reportedSlow = true;
                            Log.Warn($"{label} Basler is only delivering {measuredFps:0.0} fps.");
                            onStalled();
                        }

                        if (loggedFps <= 0 || (Math.Abs(measuredFps - loggedFps) > loggedFps * 0.25 && fpsLogClock.Elapsed > TimeSpan.FromSeconds(10)))
                        {
                            Log.Info($"{label} Basler measured {measuredFps:0.0} fps.");
                            loggedFps = measuredFps;
                            fpsLogClock.Restart();
                        }
                    }

                    if (paintClock.ElapsedMilliseconds >= 33)
                    {
                        paintClock.Restart();
                        onPreviewFrame(monoMat, measuredFps);
                    }
                }
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or TypeInitializationException or BadImageFormatException or FileNotFoundException)
        {
            Log.Error($"{label} Basler pylon runtime is not installed.", ex);
            onError("Basler pylon runtime (v12) is not installed on this PC.");
        }
        catch (Exception ex)
        {
            Log.Error($"{label} Basler capture stopped with an error.", ex);
            var message = ex.Message.Contains("exclusively opened", StringComparison.OrdinalIgnoreCase)
                ? "Basler camera is open in another app (e.g. pylon Viewer). Close it or replug the camera."
                : ex.Message;
            onError(message);
        }
        finally
        {
            if (camera is not null)
            {
                try
                {
                    if (camera.StreamGrabber is { IsGrabbing: true })
                    {
                        camera.StreamGrabber.Stop();
                    }
                }
                catch
                {
                }

                try
                {
                    if (camera.IsOpen)
                    {
                        camera.Close();
                    }
                }
                catch
                {
                }

                try
                {
                    camera.Dispose();
                }
                catch
                {
                    GC.SuppressFinalize(camera);
                }
            }
        }
    }

    private static Camera? OpenBySerial(string serial)
    {
        var infos = CameraFinder.Enumerate();
        var match = infos.FirstOrDefault(info =>
            info.ContainsKey(CameraInfoKey.SerialNumber)
            && string.Equals(info[CameraInfoKey.SerialNumber], serial, StringComparison.OrdinalIgnoreCase));
        if (match is null)
        {
            return null;
        }

        var camera = new Camera(match);
        try
        {
            camera.Open();
            return camera;
        }
        catch
        {
            // Dispose eagerly and suppress finalization so a failed Open() never crashes the GC finalizer thread inside native pylon.
            try
            {
                camera.Dispose();
            }
            catch
            {
            }

            GC.SuppressFinalize(camera);
            throw;
        }
    }

    private static void ConfigureInitial(Camera camera, string label, IReadOnlyDictionary<string, double>? controls)
    {
        // Configure continuous free-running acquisition directly (avoids registering a CameraOpened native callback).
        TrySetEnum(camera, PLCamera.TriggerSelector, PLCamera.TriggerSelector.FrameStart);
        TrySetEnum(camera, PLCamera.TriggerMode, PLCamera.TriggerMode.Off);
        TrySetEnum(camera, PLCamera.TriggerSelector, PLCamera.TriggerSelector.AcquisitionStart);
        TrySetEnum(camera, PLCamera.TriggerMode, PLCamera.TriggerMode.Off);
        TrySetEnum(camera, PLCamera.AcquisitionMode, PLCamera.AcquisitionMode.Continuous);

        TrySetEnum(camera, PLCamera.PixelFormat, PLCamera.PixelFormat.Mono8);
        TrySetEnum(camera, PLCamera.ExposureAuto, PLCamera.ExposureAuto.Off);
        TrySetEnum(camera, PLCamera.GainAuto, PLCamera.GainAuto.Off);
        TrySetBool(camera, PLCamera.AcquisitionFrameRateEnable, false);

        // Allocate plenty of grab buffers for 220-350+ fps so frames never drop during GC/OS hiccups.
        if (camera.Parameters.Contains(PLCameraInstance.MaxNumBuffer))
        {
            camera.Parameters[PLCameraInstance.MaxNumBuffer].TrySetValue(24);
        }

        if (controls is not null && controls.Count > 0)
        {
            ApplyControlsLocked(camera, controls);
            // If older saved controls didn't specify Gamma yet, apply a smooth shadow-lifting default (0.60) in 12-bit hardware.
            if (!controls.ContainsKey("Gamma"))
            {
                ApplyGamma(camera, 0.60);
            }
        }
        else
        {
            // Default to 2x2 Sum binning (full wide-angle FOV at 728x544, 2-4x brighter, 4x faster saves),
            // 800 us shutter (avoids ProTee/IR strobe ghosting), 6 dB gain, and 0.60 hardware gamma.
            ApplyBinning(camera, 2, useSum: true);
            ResetFullRoi(camera);
            TrySetFloat(camera, PLCamera.ExposureTime, 800);
            TrySetFloat(camera, PLCamera.Gain, 6.0);
            ApplyGamma(camera, 0.60);
        }

        var snap = ReadSnapshot(camera);
        var binLabel = snap.Binning > 1 ? $"{snap.Binning}x{snap.Binning} {(snap.BinningSum ? "Sum" : "Avg")}" : "1x1";
        Log.Info($"{label} Basler opened: {snap.Width}x{snap.Height} (bin {binLabel}, offset {snap.OffsetX},{snap.OffsetY}), exposure {snap.ExposureUs:0} us, gain {snap.GainDb:0.0} dB, gamma {snap.Gamma:0.00}, expected {snap.ResultingFrameRate:0.0} fps.");
    }

    private static void HandleSettingsRequest(Camera camera, string label, BaslerSettingsRequest request)
    {
        var grabber = camera.StreamGrabber;
        try
        {
            if (request.Patch is { } patch)
            {
                var geometryChanged = HasGeometryChanged(camera, patch);
                if (geometryChanged && grabber is { IsGrabbing: true })
                {
                    grabber.Stop();
                }

                ApplyControlsLocked(camera, ToControlDictionary(patch));

                if (geometryChanged && grabber is { IsGrabbing: false })
                {
                    grabber.Start(GrabStrategy.OneByOne, GrabLoop.ProvidedByUser);
                }
            }

            request.Completion.TrySetResult(ReadSnapshot(camera));
        }
        catch (Exception ex)
        {
            Log.Warn($"{label} Basler settings update failed.", ex);
            if (grabber is { IsGrabbing: false })
            {
                try
                {
                    grabber.Start(GrabStrategy.OneByOne, GrabLoop.ProvidedByUser);
                }
                catch
                {
                }
            }

            request.Completion.TrySetException(ex);
        }
    }

    private static bool HasGeometryChanged(Camera camera, BaslerCameraSettingsPatch patch)
    {
        var curW = (int)camera.Parameters[PLCamera.Width].GetValue();
        var curH = (int)camera.Parameters[PLCamera.Height].GetValue();
        var curX = (int)camera.Parameters[PLCamera.OffsetX].GetValue();
        var curY = (int)camera.Parameters[PLCamera.OffsetY].GetValue();
        var curRevX = camera.Parameters.Contains(PLCamera.ReverseX) && camera.Parameters[PLCamera.ReverseX].GetValue();
        var curRevY = camera.Parameters.Contains(PLCamera.ReverseY) && camera.Parameters[PLCamera.ReverseY].GetValue();
        ReadBinning(camera, out _, out _, out var curBin, out var curSum);
        return patch.Width <= 0 || patch.Height <= 0
            || curW != patch.Width || curH != patch.Height || curX != patch.OffsetX || curY != patch.OffsetY
            || curRevX != patch.ReverseX || curRevY != patch.ReverseY
            || curBin != patch.Binning || (patch.Binning > 1 && curSum != patch.BinningSum);
    }

    private static void ApplyControlsLocked(Camera camera, IReadOnlyDictionary<string, double> values)
    {
        var wParam = camera.Parameters[PLCamera.Width];
        var hParam = camera.Parameters[PLCamera.Height];
        var xParam = camera.Parameters[PLCamera.OffsetX];
        var yParam = camera.Parameters[PLCamera.OffsetY];

        // Binning must be applied before ROI because it changes WidthMax/HeightMax.
        var binningChanged = false;
        if (values.TryGetValue("Binning", out var binVal) && binVal >= 1)
        {
            var desiredBin = Math.Clamp((int)Math.Round(binVal), 1, 2);
            var desiredSum = !values.TryGetValue("BinningSum", out var sumVal) || sumVal >= 0.5;
            ReadBinning(camera, out var canBin, out _, out var curBin, out var curSum);
            if (canBin && (curBin != desiredBin || (desiredBin > 1 && curSum != desiredSum)))
            {
                if (xParam.IsWritable) xParam.TrySetValue(0);
                if (yParam.IsWritable) yParam.TrySetValue(0);
                ApplyBinning(camera, desiredBin, desiredSum);
                binningChanged = true;
            }
        }

        if (values.TryGetValue("RoiWidth", out var rw) && values.TryGetValue("RoiHeight", out var rh) && rw > 0 && rh > 0)
        {
            // Reset offsets to 0 first so Width/Height can grow to their true maximum.
            if (xParam.IsWritable) xParam.TrySetValue(0);
            if (yParam.IsWritable) yParam.TrySetValue(0);

            var maxW = (int)wParam.GetMaximum();
            var maxH = (int)hParam.GetMaximum();
            var targetW = Align((int)Math.Round(rw), (int)wParam.GetMinimum(), maxW, (int)wParam.GetIncrement());
            var targetH = Align((int)Math.Round(rh), (int)hParam.GetMinimum(), maxH, (int)hParam.GetIncrement());
            if (wParam.IsWritable) wParam.TrySetValue(targetW);
            if (hParam.IsWritable) hParam.TrySetValue(targetH);

            var maxOffX = (int)xParam.GetMaximum();
            var maxOffY = (int)yParam.GetMaximum();
            var rawOffX = values.TryGetValue("RoiOffsetX", out var ox) && ox >= 0 ? (int)Math.Round(ox) : maxOffX / 2;
            var rawOffY = values.TryGetValue("RoiOffsetY", out var oy) && oy >= 0 ? (int)Math.Round(oy) : maxOffY / 2;

            var alignedX = Align(rawOffX, 0, maxOffX, Math.Max(1, (int)xParam.GetIncrement()));
            var alignedY = Align(rawOffY, 0, maxOffY, Math.Max(1, (int)yParam.GetIncrement()));
            if (xParam.IsWritable) xParam.TrySetValue(alignedX);
            if (yParam.IsWritable) yParam.TrySetValue(alignedY);
        }
        else if (binningChanged || (values.TryGetValue("RoiWidth", out var zW) && zW <= 0))
        {
            ResetFullRoi(camera);
        }

        if (values.TryGetValue("ReverseX", out var revX))
        {
            TrySetBool(camera, PLCamera.ReverseX, revX >= 0.5);
        }

        if (values.TryGetValue("ReverseY", out var revY))
        {
            TrySetBool(camera, PLCamera.ReverseY, revY >= 0.5);
        }

        if (values.TryGetValue("ExposureUs", out var exp) && exp > 0)
        {
            TrySetFloat(camera, PLCamera.ExposureTime, exp);
        }

        if (values.TryGetValue("GainDb", out var gain))
        {
            TrySetFloat(camera, PLCamera.Gain, gain);
        }

        if (values.TryGetValue("Gamma", out var gamma) && gamma > 0)
        {
            ApplyGamma(camera, gamma);
        }
    }

    private static void ResetFullRoi(Camera camera)
    {
        var wParam = camera.Parameters[PLCamera.Width];
        var hParam = camera.Parameters[PLCamera.Height];
        var xParam = camera.Parameters[PLCamera.OffsetX];
        var yParam = camera.Parameters[PLCamera.OffsetY];
        if (xParam.IsWritable) xParam.TrySetValue(0);
        if (yParam.IsWritable) yParam.TrySetValue(0);
        if (wParam.IsWritable) wParam.TrySetValue((int)wParam.GetMaximum());
        if (hParam.IsWritable) hParam.TrySetValue((int)hParam.GetMaximum());
    }

    private static void ApplyBinning(Camera camera, int factor, bool useSum)
    {
        var mode = useSum ? "Sum" : "Average";
        TrySetEnum(camera, PLCamera.BinningHorizontalMode, mode);
        TrySetEnum(camera, PLCamera.BinningVerticalMode, mode);
        TrySetEnum(camera, PLCamera.BinningModeHorizontal, mode);
        TrySetEnum(camera, PLCamera.BinningModeVertical, mode);

        if (camera.Parameters.Contains(PLCamera.BinningHorizontal) && camera.Parameters[PLCamera.BinningHorizontal].IsWritable)
        {
            var p = camera.Parameters[PLCamera.BinningHorizontal];
            p.TrySetValue(Math.Clamp(factor, (int)p.GetMinimum(), (int)p.GetMaximum()));
        }

        if (camera.Parameters.Contains(PLCamera.BinningVertical) && camera.Parameters[PLCamera.BinningVertical].IsWritable)
        {
            var p = camera.Parameters[PLCamera.BinningVertical];
            p.TrySetValue(Math.Clamp(factor, (int)p.GetMinimum(), (int)p.GetMaximum()));
        }
    }

    private static void ReadBinning(Camera camera, out bool canBinning, out bool canSum, out int factor, out bool isSum)
    {
        canBinning = camera.Parameters.Contains(PLCamera.BinningHorizontal)
            && camera.Parameters.Contains(PLCamera.BinningVertical)
            && camera.Parameters[PLCamera.BinningHorizontal].IsReadable
            && camera.Parameters[PLCamera.BinningHorizontal].GetMaximum() >= 2
            && camera.Parameters[PLCamera.BinningVertical].GetMaximum() >= 2;
        factor = canBinning ? (int)camera.Parameters[PLCamera.BinningHorizontal].GetValue() : 1;

        canSum = false;
        isSum = false;
        IEnumParameter? modeParam = null;
        if (camera.Parameters.Contains(PLCamera.BinningHorizontalMode))
        {
            modeParam = camera.Parameters[PLCamera.BinningHorizontalMode];
        }
        else if (camera.Parameters.Contains(PLCamera.BinningModeHorizontal))
        {
            modeParam = camera.Parameters[PLCamera.BinningModeHorizontal];
        }

        if (modeParam is { IsReadable: true })
        {
            canSum = modeParam.CanSetValue("Sum");
            isSum = string.Equals(modeParam.GetValue(), "Sum", StringComparison.OrdinalIgnoreCase);
        }
    }

    private static void ApplyGamma(Camera camera, double gamma)
    {
        TrySetBool(camera, PLCamera.GammaEnable, true);
        TrySetEnum(camera, PLCamera.GammaSelector, "User");
        TrySetFloat(camera, PLCamera.Gamma, gamma);
    }

    private static BaslerCameraSettingsSnapshot ReadSnapshot(Camera camera)
    {
        var wParam = camera.Parameters[PLCamera.Width];
        var hParam = camera.Parameters[PLCamera.Height];
        var xParam = camera.Parameters[PLCamera.OffsetX];
        var yParam = camera.Parameters[PLCamera.OffsetY];

        var curW = (int)wParam.GetValue();
        var curH = (int)hParam.GetValue();
        var curX = (int)xParam.GetValue();
        var curY = (int)yParam.GetValue();

        var sensorW = camera.Parameters.Contains(PLCamera.WidthMax)
            ? (int)camera.Parameters[PLCamera.WidthMax].GetValue()
            : curW + (int)xParam.GetMaximum();
        var sensorH = camera.Parameters.Contains(PLCamera.HeightMax)
            ? (int)camera.Parameters[PLCamera.HeightMax].GetValue()
            : curH + (int)yParam.GetMaximum();

        ReadFloatRange(camera, PLCamera.ExposureTime, 50, 20000, 1000, out var minExp, out var maxExp, out var curExp);
        ReadFloatRange(camera, PLCamera.Gain, 0, 24, 0, out var minGain, out var maxGain, out var curGain);
        var canGamma = camera.Parameters.Contains(PLCamera.Gamma) && camera.Parameters[PLCamera.Gamma].IsReadable;
        ReadFloatRange(camera, PLCamera.Gamma, 0.25, 2.0, 1.0, out var minGamma, out var maxGamma, out var curGamma);
        ReadBinning(camera, out var canBinning, out var canSumBinning, out var binning, out var binningSum);

        var canRevX = camera.Parameters.Contains(PLCamera.ReverseX) && camera.Parameters[PLCamera.ReverseX].IsReadable;
        var canRevY = camera.Parameters.Contains(PLCamera.ReverseY) && camera.Parameters[PLCamera.ReverseY].IsReadable;
        var revX = canRevX && camera.Parameters[PLCamera.ReverseX].GetValue();
        var revY = canRevY && camera.Parameters[PLCamera.ReverseY].GetValue();

        return new BaslerCameraSettingsSnapshot(
            SensorWidth: sensorW,
            SensorHeight: sensorH,
            MinWidth: (int)wParam.GetMinimum(),
            MinHeight: (int)hParam.GetMinimum(),
            WidthInc: Math.Max(1, (int)wParam.GetIncrement()),
            HeightInc: Math.Max(1, (int)hParam.GetIncrement()),
            OffsetXInc: Math.Max(1, (int)xParam.GetIncrement()),
            OffsetYInc: Math.Max(1, (int)yParam.GetIncrement()),
            Width: curW,
            Height: curH,
            OffsetX: curX,
            OffsetY: curY,
            MinExposureUs: minExp,
            MaxExposureUs: maxExp,
            ExposureUs: curExp,
            MinGainDb: minGain,
            MaxGainDb: maxGain,
            GainDb: curGain,
            CanGamma: canGamma,
            MinGamma: minGamma,
            MaxGamma: maxGamma,
            Gamma: curGamma,
            CanBinning: canBinning,
            CanSumBinning: canSumBinning,
            Binning: binning,
            BinningSum: binningSum,
            CanReverseX: canRevX,
            ReverseX: revX,
            CanReverseY: canRevY,
            ReverseY: revY,
            ResultingFrameRate: ReadResultingFps(camera));
    }

    private static double ReadResultingFps(Camera camera)
    {
        if (camera.Parameters.Contains(PLCamera.ResultingFrameRate) && camera.Parameters[PLCamera.ResultingFrameRate].IsReadable)
        {
            return camera.Parameters[PLCamera.ResultingFrameRate].GetValue();
        }

        if (camera.Parameters.Contains(PLCamera.ResultingFrameRateAbs) && camera.Parameters[PLCamera.ResultingFrameRateAbs].IsReadable)
        {
            return camera.Parameters[PLCamera.ResultingFrameRateAbs].GetValue();
        }

        return 0;
    }

    private static void ReadFloatRange(Camera camera, FloatName paramName, double fallbackMin, double fallbackMax, double fallbackVal, out double min, out double max, out double current)
    {
        if (camera.Parameters.Contains(paramName) && camera.Parameters[paramName].IsReadable)
        {
            var p = camera.Parameters[paramName];
            min = p.GetMinimum();
            max = p.GetMaximum();
            current = p.GetValue();
            return;
        }

        min = fallbackMin;
        max = fallbackMax;
        current = fallbackVal;
    }

    private static void TrySetFloat(Camera camera, FloatName paramName, double value)
    {
        if (camera.Parameters.Contains(paramName) && camera.Parameters[paramName].IsWritable)
        {
            var p = camera.Parameters[paramName];
            var clamped = Math.Clamp(value, p.GetMinimum(), p.GetMaximum());
            p.TrySetValue(clamped);
        }
    }

    private static void TrySetBool(Camera camera, BooleanName paramName, bool value)
    {
        if (camera.Parameters.Contains(paramName) && camera.Parameters[paramName].IsWritable)
        {
            camera.Parameters[paramName].TrySetValue(value);
        }
    }

    private static void TrySetEnum(Camera camera, EnumName paramName, string value)
    {
        if (camera.Parameters.Contains(paramName) && camera.Parameters[paramName].IsWritable)
        {
            camera.Parameters[paramName].TrySetValue(value);
        }
    }

    private static int Align(int value, int min, int max, int increment)
    {
        var clamped = Math.Clamp(value, min, max);
        if (increment <= 1)
        {
            return clamped;
        }

        return min + ((clamped - min) / increment) * increment;
    }

    private static void CopyMono8(byte[] pixels, int width, int height, int paddingX, Mat destination)
    {
        if (destination.Rows != height || destination.Cols != width || destination.Type() != MatType.CV_8UC1)
        {
            destination.Create(height, width, MatType.CV_8UC1);
        }

        var dstStep = (int)destination.Step();
        var srcStride = width + paddingX;
        if (paddingX == 0 && dstStep == width)
        {
            Marshal.Copy(pixels, 0, destination.Data, width * height);
            return;
        }

        for (var row = 0; row < height; row++)
        {
            Marshal.Copy(pixels, row * srcStride, IntPtr.Add(destination.Data, row * dstStep), width);
        }
    }
}

public sealed class BaslerSettingsRequest
{
    public BaslerCameraSettingsPatch? Patch { get; init; }

    public TaskCompletionSource<BaslerCameraSettingsSnapshot> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
}
