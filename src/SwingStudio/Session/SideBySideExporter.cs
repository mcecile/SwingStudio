using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using OpenCvSharp;

namespace SwingStudio.Session;

/// <summary>Exports a synced side-by-side 60 fps (1/3x slow-motion) H.264 MP4 with burned-in drawings and tempo info.</summary>
public static class SideBySideExporter
{
    public const int OutputFps = 60;
    public const double PlaybackSpeed = 1d / 3d;
    private const int BitrateBps = 5_000_000;

    public static string ExportPath(string sessionRoot, string swingName)
    {
        var exportsDir = Path.Combine(sessionRoot, "Exports");
        Directory.CreateDirectory(exportsDir);
        var safeName = SanitizeFileName(swingName);
        return Path.Combine(exportsDir, safeName + ".mp4");
    }

    public static string Export(string swingFolder, string sessionRoot, SwingSession session, string swingName)
    {
        var pathA = Path.Combine(swingFolder, SwingSession.CameraAVideoFileName);
        var tsPathA = Path.Combine(swingFolder, SwingSession.CameraATimestampsFileName);
        var pathB = Path.Combine(swingFolder, SwingSession.CameraBVideoFileName);
        var tsPathB = Path.Combine(swingFolder, SwingSession.CameraBTimestampsFileName);

        var hasA = File.Exists(pathA);
        var hasB = File.Exists(pathB);
        if (!hasA && !hasB)
        {
            throw new IOException("No recorded camera videos were found for this swing.");
        }

        var framesA = hasA ? LoadTrack(pathA, tsPathA) : [];
        var framesB = hasB ? LoadTrack(pathB, tsPathB) : [];
        try
        {
            if (framesA.Count == 0 && framesB.Count == 0)
            {
                throw new IOException("No readable video frames were found for this swing.");
            }

            var hasBoth = framesA.Count > 0 && framesB.Count > 0;
            var hA = framesA.Count > 0 ? framesA[0].Frame.Height : 0;
            var hB = framesB.Count > 0 ? framesB[0].Frame.Height : 0;
            var paneH = MakeEven(Math.Min(720, Math.Max(hA, hB)));
            var paneAW = framesA.Count > 0 ? MakeEven((int)Math.Round(framesA[0].Frame.Width * (paneH / (double)framesA[0].Frame.Height))) : 0;
            var paneBW = framesB.Count > 0 ? MakeEven((int)Math.Round(framesB[0].Frame.Width * (paneH / (double)framesB[0].Frame.Height))) : 0;

            // Keep combined width <= 1920 so 60 fps H.264 stays within Main Profile Level 4.2 for mobile/coach playback.
            var totalW = hasBoth ? paneAW + paneBW : Math.Max(paneAW, paneBW);
            if (totalW > 1920)
            {
                var scale = 1920d / totalW;
                paneH = MakeEven((int)Math.Floor(paneH * scale));
                paneAW = framesA.Count > 0 ? MakeEven((int)Math.Floor(paneAW * scale)) : 0;
                paneBW = framesB.Count > 0 ? MakeEven((int)Math.Floor(paneBW * scale)) : 0;
            }

            var outW = MakeEven(hasBoth ? paneAW + paneBW : Math.Max(paneAW, paneBW));
            var outH = paneH;

            var durationMs = Math.Max(
                framesA.Count > 0 ? framesA[^1].Ms : 0,
                framesB.Count > 0 ? framesB[^1].Ms : 0);
            if (durationMs <= 1)
            {
                durationMs = 1000;
            }

            var outputPath = ExportPath(sessionRoot, swingName);
            var tempPath = outputPath + ".tmp.mp4";
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }

            var tempo = TourTempo.Measure(session.TempoStartMs, session.TempoTopMs, session.TempoImpactMs);
            var caption = BuildCaption(swingName, tempo);
            var stepSessionMs = (1000d / OutputFps) * PlaybackSpeed;
            var totalOutFrames = Math.Max(1, (int)Math.Ceiling(durationMs / stepSessionMs) + 1);

            using (var writer = new MfH264Writer(tempPath, outW, outH, OutputFps, BitrateBps))
            using (var canvas = new Mat(outH, outW, MatType.CV_8UC3))
            using (var bgra = new Mat(outH, outW, MatType.CV_8UC4))
            using (var resizedA = new Mat())
            using (var resizedB = new Mat())
            {
                var idxA = 0;
                var idxB = 0;
                for (var outIndex = 0; outIndex < totalOutFrames; outIndex++)
                {
                    var sessionMs = Math.Min(durationMs, outIndex * stepSessionMs);
                    canvas.SetTo(Scalar.Black);

                    if (framesA.Count > 0)
                    {
                        idxA = AdvanceIndex(framesA, idxA, sessionMs);
                        CopyIntoPane(framesA[idxA].Frame, canvas, new Rect(0, 0, paneAW, outH), resizedA);
                        BurnDrawings(canvas, session.Drawings, "A", 0, paneAW, outH, sessionMs);
                    }

                    if (framesB.Count > 0)
                    {
                        idxB = AdvanceIndex(framesB, idxB, sessionMs);
                        var offsetX = hasBoth ? paneAW : 0;
                        CopyIntoPane(framesB[idxB].Frame, canvas, new Rect(offsetX, 0, paneBW, outH), resizedB);
                        BurnDrawings(canvas, session.Drawings, "B", offsetX, paneBW, outH, sessionMs);
                    }

                    if (hasBoth)
                    {
                        Cv2.Line(canvas, new Point(paneAW, 0), new Point(paneAW, outH - 1), new Scalar(48, 48, 48), 2);
                    }

                    BurnCaption(canvas, caption, outW, outH);

                    Cv2.CvtColor(canvas, bgra, ColorConversionCodes.BGR2BGRA);
                    writer.WriteBgraFrame(bgra);
                }

                writer.FinalizeVideo();
            }

            File.Move(tempPath, outputPath, overwrite: true);
            Log.Info($"Exported side-by-side H.264 MP4 ({outW}x{outH}, {OutputFps} fps @ 1/3x, {totalOutFrames} frames) to {outputPath}.");
            return outputPath;
        }
        finally
        {
            foreach (var f in framesA)
            {
                f.Frame.Dispose();
            }

            foreach (var f in framesB)
            {
                f.Frame.Dispose();
            }
        }
    }

    private static string BuildCaption(string swingName, TourTempoMeasurement? tempo)
    {
        var label = swingName.Trim();
        if (tempo is not null)
        {
            return $"{label}  |  {tempo.BackFrames30:0.0}/{tempo.DownFrames30:0.0} ({tempo.Ratio:0.0}:1)  |  1/3x";
        }

        return $"{label}  |  1/3x";
    }

    private static void BurnCaption(Mat canvas, string text, int width, int height)
    {
        var scale = Math.Clamp(height / 760.0, 0.45, 0.9);
        var thickness = Math.Max(1, (int)Math.Round(scale * 2.2));
        var size = Cv2.GetTextSize(text, HersheyFonts.HersheySimplex, scale, thickness, out var baseline);
        var padX = Math.Max(8, (int)(scale * 16));
        var padY = Math.Max(5, (int)(scale * 10));
        var boxW = Math.Min(width - 16, size.Width + padX * 2);
        var boxH = size.Height + baseline + padY * 2;
        var x = 10;
        var y = 10;

        var rect = new Rect(x, y, boxW, boxH);
        using var roi = new Mat(canvas, rect);
        using var dark = new Mat(rect.Size, MatType.CV_8UC3, new Scalar(20, 20, 20));
        Cv2.AddWeighted(roi, 0.38, dark, 0.62, 0, roi);

        var textOrigin = new Point(x + padX, y + padY + size.Height);
        Cv2.PutText(canvas, text, textOrigin, HersheyFonts.HersheySimplex, scale, new Scalar(238, 238, 238), thickness, LineTypes.AntiAlias);
    }

    private static void BurnDrawings(Mat canvas, IReadOnlyList<SwingStroke>? drawings, string camera, int offsetX, int paneW, int paneH, double sessionMs)
    {
        if (drawings is null || drawings.Count == 0 || paneW <= 0 || paneH <= 0)
        {
            return;
        }

        var lineThickness = Math.Max(2, (int)Math.Round(paneH / 240.0));
        var fontScale = Math.Clamp(paneH / 520.0, 0.55, 1.2);
        var fontThickness = Math.Max(1, (int)Math.Round(fontScale * 2.4));

        foreach (var stroke in drawings)
        {
            if (!string.Equals(stroke.Camera, camera, StringComparison.OrdinalIgnoreCase) || stroke.SessionMs > sessionMs + 0.05)
            {
                continue;
            }

            var color = ParseHexBgr(stroke.Color);
            if (stroke.Tool == "line" && stroke.Points.Count >= 4)
            {
                var p1 = ToPixel(offsetX, paneW, paneH, stroke.Points[0], stroke.Points[1]);
                var p2 = ToPixel(offsetX, paneW, paneH, stroke.Points[2], stroke.Points[3]);
                Cv2.Line(canvas, p1, p2, color, lineThickness, LineTypes.AntiAlias);
            }
            else if (stroke.Tool == "circle" && stroke.Points.Count >= 3)
            {
                var center = ToPixel(offsetX, paneW, paneH, stroke.Points[0], stroke.Points[1]);
                var radius = Math.Max(1, (int)Math.Round(stroke.Points[2] * paneW));
                Cv2.Circle(canvas, center, radius, color, lineThickness, LineTypes.AntiAlias);
            }
            else if (stroke.Tool == "angle" && stroke.Points.Count >= 6)
            {
                var vertex = ToPixel(offsetX, paneW, paneH, stroke.Points[0], stroke.Points[1]);
                var first = ToPixel(offsetX, paneW, paneH, stroke.Points[2], stroke.Points[3]);
                var second = ToPixel(offsetX, paneW, paneH, stroke.Points[4], stroke.Points[5]);
                Cv2.Line(canvas, vertex, first, color, lineThickness, LineTypes.AntiAlias);
                Cv2.Line(canvas, vertex, second, color, lineThickness, LineTypes.AntiAlias);

                var degrees = SmallerAngleDegrees(vertex, first, second);
                var label = degrees.ToString("0", CultureInfo.InvariantCulture) + " deg";
                var textPos = new Point(
                    Math.Clamp(vertex.X + 10, offsetX + 4, offsetX + paneW - 60),
                    Math.Clamp(vertex.Y - 12, 20, paneH - 8));
                Cv2.PutText(canvas, label, textPos, HersheyFonts.HersheySimplex, fontScale, new Scalar(0, 0, 0), fontThickness + 2, LineTypes.AntiAlias);
                Cv2.PutText(canvas, label, textPos, HersheyFonts.HersheySimplex, fontScale, color, fontThickness, LineTypes.AntiAlias);
            }
        }
    }

    private static Point ToPixel(int offsetX, int paneW, int paneH, double nx, double ny) =>
        new(offsetX + (int)Math.Round(nx * paneW), (int)Math.Round(ny * paneH));

    private static double SmallerAngleDegrees(Point vertex, Point first, Point second)
    {
        var start = Math.Atan2(first.Y - vertex.Y, first.X - vertex.X);
        var end = Math.Atan2(second.Y - vertex.Y, second.X - vertex.X);
        var diff = Math.Abs(start - end);
        if (diff > Math.PI)
        {
            diff = 2 * Math.PI - diff;
        }

        return diff * 180d / Math.PI;
    }

    private static Scalar ParseHexBgr(string? hex)
    {
        if (!string.IsNullOrWhiteSpace(hex))
        {
            var trimmed = hex.Trim().TrimStart('#');
            if (trimmed.Length == 6
                && byte.TryParse(trimmed[..2], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var r)
                && byte.TryParse(trimmed.Substring(2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var g)
                && byte.TryParse(trimmed.Substring(4, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var b))
            {
                return new Scalar(b, g, r);
            }
        }

        return new Scalar(138, 224, 255); // #FFE08A in BGR
    }

    private static void CopyIntoPane(Mat source, Mat destination, Rect targetRect, Mat resizeScratch)
    {
        using var roi = new Mat(destination, targetRect);
        if (source.Width == targetRect.Width && source.Height == targetRect.Height)
        {
            source.CopyTo(roi);
        }
        else
        {
            Cv2.Resize(source, resizeScratch, targetRect.Size, 0, 0, InterpolationFlags.Lanczos4);
            resizeScratch.CopyTo(roi);
        }
    }

    private static int AdvanceIndex(List<(double Ms, Mat Frame)> frames, int current, double targetMs)
    {
        while (current + 1 < frames.Count && frames[current + 1].Ms <= targetMs)
        {
            current++;
        }

        if (current + 1 < frames.Count
            && Math.Abs(frames[current + 1].Ms - targetMs) < Math.Abs(frames[current].Ms - targetMs))
        {
            return current + 1;
        }

        return current;
    }

    private static List<(double Ms, Mat Frame)> LoadTrack(string videoPath, string timestampsPath)
    {
        var timestamps = new List<double>();
        if (File.Exists(timestampsPath))
        {
            foreach (var line in File.ReadLines(timestampsPath).Skip(1))
            {
                var parts = line.Split(',');
                if (parts.Length >= 2 && double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var ms))
                {
                    timestamps.Add(ms);
                }
            }
        }

        var list = new List<(double Ms, Mat Frame)>();
        using var cap = new VideoCapture(videoPath);
        if (!cap.IsOpened())
        {
            return list;
        }

        var fallbackFps = cap.Fps > 1 ? cap.Fps : 60d;
        using var temp = new Mat();
        var index = 0;
        while (cap.Read(temp) && !temp.Empty())
        {
            var ms = index < timestamps.Count ? timestamps[index] : index * (1000d / fallbackFps);
            var bgr = new Mat();
            if (temp.Channels() == 3)
            {
                temp.CopyTo(bgr);
            }
            else if (temp.Channels() == 1)
            {
                Cv2.CvtColor(temp, bgr, ColorConversionCodes.GRAY2BGR);
            }
            else
            {
                Cv2.CvtColor(temp, bgr, ColorConversionCodes.BGRA2BGR);
            }

            list.Add((ms, bgr));
            index++;
        }

        return list;
    }

    private static int MakeEven(int value) => Math.Max(2, value & ~1);

    private static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var chars = name.Trim().Select(c => invalid.Contains(c) ? '-' : c).ToArray();
        var cleaned = new string(chars).Trim(' ', '.');
        return string.IsNullOrWhiteSpace(cleaned) ? "Swing" : cleaned;
    }

    /// <summary>Minimal Windows Media Foundation H.264 (avc1) MP4 writer using IMFSinkWriter.</summary>
    private sealed class MfH264Writer : IDisposable
    {
        private const int MfVersion = 0x00020070;
        private const int MfStartupLite = 1;
        private const uint VideoInterlaceProgressive = 2;
        private const uint H264ProfileMain = 77;

        private static readonly Guid MfMediaTypeVideo = new("73646976-0000-0010-8000-00AA00389B71");
        private static readonly Guid MfVideoFormatH264 = new("34363248-0000-0010-8000-00AA00389B71");
        private static readonly Guid MfVideoFormatRgb32 = new("00000016-0000-0010-8000-00AA00389B71");
        private static readonly Guid MfMtMajorType = new("48EBA18E-F8C9-4687-BF11-0A74C9F96A8F");
        private static readonly Guid MfMtSubtype = new("F7E34C9A-42E8-4714-B74B-CB29D72C35E5");
        private static readonly Guid MfMtAvgBitrate = new("20332624-FB0D-4D9E-BD0D-CBF6786C102E");
        private static readonly Guid MfMtInterlaceMode = new("E2724BB8-E676-4806-B4B2-A8D6EFB44CCD");
        private static readonly Guid MfMtFrameSize = new("1652C33D-D6B2-4012-B834-72030849A37D");
        private static readonly Guid MfMtFrameRate = new("C459A2E8-3D2C-4E44-B132-FEE5156C7BB0");
        private static readonly Guid MfMtPixelAspectRatio = new("C6376A1E-8D0A-4027-BE45-6D9A0AD39BB6");
        private static readonly Guid MfMtDefaultStride = new("644B4E48-1E02-4516-B0EB-C01CA9D49AC6");
        private static readonly Guid MfMtMpeg2Profile = new("AD76A80B-2D5C-4E0B-B375-64E520137036");
        private static readonly Guid MfReadWriteEnableHardwareTransforms = new("A634A91C-822B-41B9-A494-4DE4643612B0");
        private static readonly Guid MfSinkWriterDisableThrottling = new("08B845D8-2B74-4AFE-9D53-BE16D2D5AE4F");

        private readonly int _width;
        private readonly int _height;
        private readonly long _frameDuration100Ns;
        private readonly bool _mfStarted;
        private readonly byte[] _copyBuffer;
        private IMFSinkWriter? _writer;
        private uint _streamIndex;
        private long _frameIndex;
        private bool _finalized;

        public MfH264Writer(string outputPath, int width, int height, int fps, int bitrateBps)
        {
            _width = width;
            _height = height;
            _frameDuration100Ns = 10_000_000L / fps;
            _copyBuffer = new byte[width * 4 * height];

            ThrowIfFailed(MFStartup(MfVersion, MfStartupLite), "MFStartup");
            _mfStarted = true;

            IMFAttributes? attributes = null;
            IMFMediaType? outType = null;
            IMFMediaType? inType = null;
            try
            {
                ThrowIfFailed(MFCreateAttributes(out attributes, 2), "MFCreateAttributes");
                ThrowIfFailed(attributes.SetUINT32(MfReadWriteEnableHardwareTransforms, 1), "EnableHWTransforms");
                ThrowIfFailed(attributes.SetUINT32(MfSinkWriterDisableThrottling, 1), "DisableThrottling");

                ThrowIfFailed(MFCreateSinkWriterFromURL(outputPath, IntPtr.Zero, attributes, out _writer), "MFCreateSinkWriterFromURL");

                ThrowIfFailed(MFCreateMediaType(out outType), "MFCreateMediaType(out)");
                ThrowIfFailed(outType.SetGUID(MfMtMajorType, MfMediaTypeVideo), "out.MajorType");
                ThrowIfFailed(outType.SetGUID(MfMtSubtype, MfVideoFormatH264), "out.Subtype");
                ThrowIfFailed(outType.SetUINT32(MfMtAvgBitrate, (uint)bitrateBps), "out.Bitrate");
                ThrowIfFailed(outType.SetUINT32(MfMtInterlaceMode, VideoInterlaceProgressive), "out.Interlace");
                ThrowIfFailed(outType.SetUINT64(MfMtFrameSize, Pack((uint)width, (uint)height)), "out.FrameSize");
                ThrowIfFailed(outType.SetUINT64(MfMtFrameRate, Pack((uint)fps, 1)), "out.FrameRate");
                ThrowIfFailed(outType.SetUINT64(MfMtPixelAspectRatio, Pack(1, 1)), "out.PAR");
                ThrowIfFailed(outType.SetUINT32(MfMtMpeg2Profile, H264ProfileMain), "out.Profile");
                ThrowIfFailed(_writer.AddStream(outType, out _streamIndex), "AddStream");

                ThrowIfFailed(MFCreateMediaType(out inType), "MFCreateMediaType(in)");
                ThrowIfFailed(inType.SetGUID(MfMtMajorType, MfMediaTypeVideo), "in.MajorType");
                ThrowIfFailed(inType.SetGUID(MfMtSubtype, MfVideoFormatRgb32), "in.Subtype");
                ThrowIfFailed(inType.SetUINT32(MfMtInterlaceMode, VideoInterlaceProgressive), "in.Interlace");
                ThrowIfFailed(inType.SetUINT64(MfMtFrameSize, Pack((uint)width, (uint)height)), "in.FrameSize");
                ThrowIfFailed(inType.SetUINT64(MfMtFrameRate, Pack((uint)fps, 1)), "in.FrameRate");
                ThrowIfFailed(inType.SetUINT64(MfMtPixelAspectRatio, Pack(1, 1)), "in.PAR");
                ThrowIfFailed(inType.SetUINT32(MfMtDefaultStride, unchecked((uint)(width * 4))), "in.Stride");
                ThrowIfFailed(_writer.SetInputMediaType(_streamIndex, inType, null), "SetInputMediaType");

                ThrowIfFailed(_writer.BeginWriting(), "BeginWriting");
            }
            catch
            {
                Dispose();
                throw;
            }
            finally
            {
                ReleaseCom(inType);
                ReleaseCom(outType);
                ReleaseCom(attributes);
            }
        }

        public void WriteBgraFrame(Mat bgra)
        {
            if (_writer is null || _finalized)
            {
                throw new InvalidOperationException("H.264 writer is not open.");
            }

            var stride = _width * 4;
            var byteLength = stride * _height;
            IMFMediaBuffer? buffer = null;
            IMFSample? sample = null;
            try
            {
                ThrowIfFailed(MFCreateMemoryBuffer((uint)byteLength, out buffer), "MFCreateMemoryBuffer");
                ThrowIfFailed(buffer.Lock(out var dstPtr, out _, out _), "Buffer.Lock");
                try
                {
                    var srcStep = (int)bgra.Step();
                    if (srcStep == stride)
                    {
                        Marshal.Copy(bgra.Data, _copyBuffer, 0, byteLength);
                        Marshal.Copy(_copyBuffer, 0, dstPtr, byteLength);
                    }
                    else
                    {
                        for (var row = 0; row < _height; row++)
                        {
                            Marshal.Copy(IntPtr.Add(bgra.Data, row * srcStep), _copyBuffer, 0, stride);
                            Marshal.Copy(_copyBuffer, 0, IntPtr.Add(dstPtr, row * stride), stride);
                        }
                    }
                }
                finally
                {
                    buffer.Unlock();
                }

                ThrowIfFailed(buffer.SetCurrentLength((uint)byteLength), "SetCurrentLength");
                ThrowIfFailed(MFCreateSample(out sample), "MFCreateSample");
                ThrowIfFailed(sample.AddBuffer(buffer), "AddBuffer");
                ThrowIfFailed(sample.SetSampleTime(_frameIndex * _frameDuration100Ns), "SetSampleTime");
                ThrowIfFailed(sample.SetSampleDuration(_frameDuration100Ns), "SetSampleDuration");
                ThrowIfFailed(_writer.WriteSample(_streamIndex, sample), "WriteSample");
                _frameIndex++;
            }
            finally
            {
                ReleaseCom(sample);
                ReleaseCom(buffer);
            }
        }

        public void FinalizeVideo()
        {
            if (_writer is not null && !_finalized)
            {
                _finalized = true;
                ThrowIfFailed(_writer.Finalize(), "Finalize");
            }
        }

        public void Dispose()
        {
            ReleaseCom(_writer);
            _writer = null;
            if (_mfStarted)
            {
                MFShutdown();
            }
        }

        private static ulong Pack(uint high, uint low) => ((ulong)high << 32) | low;

        private static void ThrowIfFailed(int hr, string step)
        {
            if (hr < 0)
            {
                throw new COMException($"Media Foundation {step} failed (0x{hr:X8}).", hr);
            }
        }

        private static void ReleaseCom(object? com)
        {
            if (com is not null && Marshal.IsComObject(com))
            {
                Marshal.ReleaseComObject(com);
            }
        }

        [DllImport("mfplat.dll", ExactSpelling = true)]
        private static extern int MFStartup(int version, int flags);

        [DllImport("mfplat.dll", ExactSpelling = true)]
        private static extern int MFShutdown();

        [DllImport("mfplat.dll", ExactSpelling = true)]
        private static extern int MFCreateAttributes(out IMFAttributes attributes, uint initialSize);

        [DllImport("mfplat.dll", ExactSpelling = true)]
        private static extern int MFCreateMediaType(out IMFMediaType mediaType);

        [DllImport("mfplat.dll", ExactSpelling = true)]
        private static extern int MFCreateMemoryBuffer(uint maxLength, out IMFMediaBuffer buffer);

        [DllImport("mfplat.dll", ExactSpelling = true)]
        private static extern int MFCreateSample(out IMFSample sample);

        [DllImport("mfreadwrite.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
        private static extern int MFCreateSinkWriterFromURL(
            [MarshalAs(UnmanagedType.LPWStr)] string outputUrl,
            IntPtr byteStream,
            IMFAttributes attributes,
            out IMFSinkWriter sinkWriter);

        [ComImport, Guid("2CD2D921-C447-44A7-A13C-4ADABFC247E3"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMFAttributes
        {
            void GetItem();
            void GetItemType();
            void CompareItem();
            void Compare();
            void GetUINT32();
            void GetUINT64();
            void GetDouble();
            void GetGUID();
            void GetStringLength();
            void GetString();
            void GetAllocatedString();
            void GetBlobSize();
            void GetBlob();
            void GetAllocatedBlob();
            void GetUnknown();
            void SetItem();
            void DeleteItem();
            void DeleteAllItems();
            [PreserveSig] int SetUINT32([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, uint unValue);
            [PreserveSig] int SetUINT64([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, ulong unValue);
            void SetDouble();
            [PreserveSig] int SetGUID([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, [In, MarshalAs(UnmanagedType.LPStruct)] Guid guidValue);
            void SetString();
            void SetBlob();
            void SetUnknown();
            void LockStore();
            void UnlockStore();
            void GetCount();
            void GetItemByIndex();
            void CopyAllItems();
        }

        [ComImport, Guid("44AE0FA8-EA31-4109-8D2E-4CAE4997C555"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMFMediaType : IMFAttributes
        {
            new void GetItem();
            new void GetItemType();
            new void CompareItem();
            new void Compare();
            new void GetUINT32();
            new void GetUINT64();
            new void GetDouble();
            new void GetGUID();
            new void GetStringLength();
            new void GetString();
            new void GetAllocatedString();
            new void GetBlobSize();
            new void GetBlob();
            new void GetAllocatedBlob();
            new void GetUnknown();
            new void SetItem();
            new void DeleteItem();
            new void DeleteAllItems();
            [PreserveSig] new int SetUINT32([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, uint unValue);
            [PreserveSig] new int SetUINT64([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, ulong unValue);
            new void SetDouble();
            [PreserveSig] new int SetGUID([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, [In, MarshalAs(UnmanagedType.LPStruct)] Guid guidValue);
            new void SetString();
            new void SetBlob();
            new void SetUnknown();
            new void LockStore();
            new void UnlockStore();
            new void GetCount();
            new void GetItemByIndex();
            new void CopyAllItems();
            void GetMajorType();
            void IsCompressedFormat();
            void IsEqual();
            void GetRepresentation();
            void FreeRepresentation();
        }

        [ComImport, Guid("045FA593-8799-42B8-BC8D-8968C6453507"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMFMediaBuffer
        {
            [PreserveSig] int Lock(out IntPtr ppbBuffer, out uint pcbMaxLength, out uint pcbCurrentLength);
            [PreserveSig] int Unlock();
            [PreserveSig] int GetCurrentLength(out uint pcbCurrentLength);
            [PreserveSig] int SetCurrentLength(uint cbCurrentLength);
            [PreserveSig] int GetMaxLength(out uint pcbMaxLength);
        }

        [ComImport, Guid("C40A00F2-B93A-4D80-AE8C-5A1C634F58E4"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMFSample : IMFAttributes
        {
            new void GetItem();
            new void GetItemType();
            new void CompareItem();
            new void Compare();
            new void GetUINT32();
            new void GetUINT64();
            new void GetDouble();
            new void GetGUID();
            new void GetStringLength();
            new void GetString();
            new void GetAllocatedString();
            new void GetBlobSize();
            new void GetBlob();
            new void GetAllocatedBlob();
            new void GetUnknown();
            new void SetItem();
            new void DeleteItem();
            new void DeleteAllItems();
            [PreserveSig] new int SetUINT32([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, uint unValue);
            [PreserveSig] new int SetUINT64([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, ulong unValue);
            new void SetDouble();
            [PreserveSig] new int SetGUID([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, [In, MarshalAs(UnmanagedType.LPStruct)] Guid guidValue);
            new void SetString();
            new void SetBlob();
            new void SetUnknown();
            new void LockStore();
            new void UnlockStore();
            new void GetCount();
            new void GetItemByIndex();
            new void CopyAllItems();
            void GetSampleFlags();
            void SetSampleFlags();
            void GetSampleTime();
            [PreserveSig] int SetSampleTime(long hnsSampleTime);
            void GetSampleDuration();
            [PreserveSig] int SetSampleDuration(long hnsSampleDuration);
            void GetBufferCount();
            void GetBufferByIndex();
            void ConvertToContiguousBuffer();
            [PreserveSig] int AddBuffer(IMFMediaBuffer pBuffer);
            void RemoveBufferByIndex();
            void RemoveAllBuffers();
            void GetTotalLength();
            void CopyToBuffer();
        }

        [ComImport, Guid("3137F1CD-FE5E-4805-A5D8-FB477448CB3D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMFSinkWriter
        {
            [PreserveSig] int AddStream(IMFMediaType pTargetMediaType, out uint pdwStreamIndex);
            [PreserveSig] int SetInputMediaType(uint dwStreamIndex, IMFMediaType pInputMediaType, IMFAttributes? pEncodingParameters);
            [PreserveSig] int BeginWriting();
            [PreserveSig] int WriteSample(uint dwStreamIndex, IMFSample pSample);
            void SendStreamTick();
            void PlaceMarker();
            void NotifyEndOfSegment();
            void Flush();
            [PreserveSig] int Finalize();
            void GetServiceForStream();
            void GetStatistics();
        }
    }
}
