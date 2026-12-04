using OpenCvSharp;
using SwingStudio.Capture;

namespace SwingStudio.Session;

/// <summary>Refines impact time by detecting the exact frame the golf ball leaves its resting spot on the mat, and syncs per-camera capture latency skew.</summary>
public static class VisualImpactDetector
{
    private readonly record struct CameraHit(double LastPresentMs, double FirstGoneMs, double Score, Point Center)
    {
        public double MidpointMs => (LastPresentMs + FirstGoneMs) * 0.5;
    }

    private static readonly object SyncGate = new();
    private static double? _lastMeasuredSkewMs;

    /// <summary>Clears the remembered A-vs-B capture latency offset (call when cameras or resolution change).</summary>
    public static void ResetSyncEstimate()
    {
        lock (SyncGate)
        {
            _lastMeasuredSkewMs = null;
        }
    }

    public static double? Detect(FrameSlice cameraA, FrameSlice cameraB, double windowStartMs, double triggerMs)
    {
        var hitA = DetectCamera(cameraA, windowStartMs, triggerMs);
        var hitB = DetectCamera(cameraB, windowStartMs, triggerMs);

        if (hitA is { } a && hitB is { } b)
        {
            var diffMs = a.MidpointMs - b.MidpointMs;
            if (Math.Abs(diffMs) <= 80)
            {
                lock (SyncGate)
                {
                    // Remember A-vs-B skew (smoothed) so even a swing where only one camera sees the ball stays synced.
                    _lastMeasuredSkewMs = _lastMeasuredSkewMs is double prev ? prev * 0.5 + diffMs * 0.5 : diffMs;
                }

                // Pick the lower-latency / closer-to-trigger camera as reference (e.g. native USB3 Basler arrives right on ProTee's trigger,
                // whereas DirectShow MJPG cameras can buffer 10-45 ms behind), then shift the lagging camera so both hit impact simultaneously.
                var useBAsRef = Math.Abs(b.MidpointMs - triggerMs) <= Math.Abs(a.MidpointMs - triggerMs);
                var reference = useBAsRef ? b.MidpointMs : a.MidpointMs;
                if (Math.Abs(diffMs) >= 2.0)
                {
                    if (useBAsRef)
                    {
                        cameraA.ShiftTimestamps(-diffMs);
                        Log.Info($"Visual impact detected at {reference:0.0} ms (trigger {triggerMs:0.0} ms; A=[{a.LastPresentMs:0.0}..{a.FirstGoneMs:0.0}] shifted {-diffMs:+0.0;-0.0} ms to sync with B=[{b.LastPresentMs:0.0}..{b.FirstGoneMs:0.0}]).");
                    }
                    else
                    {
                        cameraB.ShiftTimestamps(diffMs);
                        Log.Info($"Visual impact detected at {reference:0.0} ms (trigger {triggerMs:0.0} ms; B=[{b.LastPresentMs:0.0}..{b.FirstGoneMs:0.0}] shifted {diffMs:+0.0;-0.0} ms to sync with A=[{a.LastPresentMs:0.0}..{a.FirstGoneMs:0.0}]).");
                    }
                }
                else
                {
                    var avg = (a.MidpointMs + b.MidpointMs) * 0.5;
                    Log.Info($"Visual impact detected at {avg:0.0} ms (trigger {triggerMs:0.0} ms; A=[{a.LastPresentMs:0.0}..{a.FirstGoneMs:0.0}], B=[{b.LastPresentMs:0.0}..{b.FirstGoneMs:0.0}]).");
                    return Math.Round(avg, 1);
                }

                return Math.Round(reference, 1);
            }

            var chosen = a.Score >= b.Score ? a.MidpointMs : b.MidpointMs;
            Log.Info($"Visual impact detected at {chosen:0.0} ms (trigger {triggerMs:0.0} ms; A=[{a.LastPresentMs:0.0}..{a.FirstGoneMs:0.0}], B=[{b.LastPresentMs:0.0}..{b.FirstGoneMs:0.0}]).");
            return Math.Round(chosen, 1);
        }

        double? rememberedSkew;
        lock (SyncGate)
        {
            rememberedSkew = _lastMeasuredSkewMs;
        }

        if (hitA is { } onlyA)
        {
            var ms = Math.Round(onlyA.MidpointMs, 1);
            if (rememberedSkew is double skew && Math.Abs(skew) >= 2.0 && cameraB.Frames.Count > 0)
            {
                cameraB.ShiftTimestamps(skew);
                Log.Info($"Visual impact detected at {ms:0.0} ms from Camera A (trigger {triggerMs:0.0} ms; A=[{onlyA.LastPresentMs:0.0}..{onlyA.FirstGoneMs:0.0}]; applied remembered B shift {skew:+0.0;-0.0} ms).");
            }
            else
            {
                Log.Info($"Visual impact detected at {ms:0.0} ms from Camera A (trigger {triggerMs:0.0} ms; A=[{onlyA.LastPresentMs:0.0}..{onlyA.FirstGoneMs:0.0}]).");
            }

            return ms;
        }

        if (hitB is { } onlyB)
        {
            var ms = Math.Round(onlyB.MidpointMs, 1);
            if (rememberedSkew is double skew && Math.Abs(skew) >= 2.0 && cameraA.Frames.Count > 0)
            {
                cameraA.ShiftTimestamps(-skew);
                Log.Info($"Visual impact detected at {ms:0.0} ms from Camera B (trigger {triggerMs:0.0} ms; B=[{onlyB.LastPresentMs:0.0}..{onlyB.FirstGoneMs:0.0}]; applied remembered A shift {-skew:+0.0;-0.0} ms).");
            }
            else
            {
                Log.Info($"Visual impact detected at {ms:0.0} ms from Camera B (trigger {triggerMs:0.0} ms; B=[{onlyB.LastPresentMs:0.0}..{onlyB.FirstGoneMs:0.0}]).");
            }

            return ms;
        }

        Log.Info($"Visual ball departure not found near {triggerMs:0.0} ms; using trigger time.");
        return null;
    }

    private static CameraHit? DetectCamera(FrameSlice slice, double windowStartMs, double triggerMs)
    {
        var frames = slice.Frames;
        if (frames.Count < 20)
        {
            return null;
        }

        var first = frames[0].Frame;
        var w = first.Width;
        var h = first.Height;
        if (w < 64 || h < 64)
        {
            return null;
        }

        double frameArea = w * h;
        // Sample pre-impact reference during the backswing (club is up in the air, leaving the ball isolated on the mat).
        var preMinMs = Math.Max(100, triggerMs - 700);
        var preMaxMs = Math.Max(preMinMs + 150, triggerMs - 150);
        var postMinMs = triggerMs + 150;

        var preIndices = new List<int>();
        var postIndices = new List<int>();
        for (var i = 0; i < frames.Count; i++)
        {
            var ms = frames[i].TimeMs - windowStartMs;
            if (ms >= preMinMs && ms <= preMaxMs)
            {
                preIndices.Add(i);
            }
            else if (ms >= postMinMs)
            {
                postIndices.Add(i);
            }
        }

        if (preIndices.Count < 3 || postIndices.Count < 3)
        {
            return null;
        }

        using var preRef = AverageGray(frames, preIndices, w, h, pickCount: 5);
        using var postRef = AverageGray(frames, postIndices, w, h, pickCount: 5);
        using var diff = new Mat();
        Cv2.Subtract(preRef, postRef, diff); // saturated: max(0, pre - post)

        var roiX = (int)(w * 0.15);
        var roiY = (int)(h * 0.55);
        var roiW = (int)(w * 0.70);
        var roiH = h - roiY;
        var roi = new Rect(roiX, roiY, roiW, roiH);

        using var diffRoi = new Mat(diff, roi);
        var minArea = Math.Max(8, (int)(frameArea * 0.00003));
        var maxArea = Math.Max(250, (int)(frameArea * 0.0020));

        var searchStart = triggerMs - 150;
        var searchEnd = triggerMs + 150;
        CameraHit? best = null;

        // Multi-threshold scan isolates a bright golf ball (diff 150-220) even when faint mat shadows (diff 25-35) surround it,
        // and still catches dimmer balls in lower-gain 1280x800 frames.
        foreach (var diffThresh in new[] { 140, 110, 75, 48, 28, 20 })
        {
            using var mask = new Mat();
            Cv2.Threshold(diffRoi, mask, diffThresh, 255, ThresholdTypes.Binary);

            using var labels = new Mat();
            using var stats = new Mat();
            using var centroids = new Mat();
            var labelCount = Cv2.ConnectedComponentsWithStats(mask, labels, stats, centroids);

            for (var label = 1; label < labelCount; label++)
            {
                var area = stats.Get<int>(label, (int)ConnectedComponentsTypes.Area);
                if (area < minArea || area > maxArea)
                {
                    continue;
                }

                var bw = stats.Get<int>(label, (int)ConnectedComponentsTypes.Width);
                var bh = stats.Get<int>(label, (int)ConnectedComponentsTypes.Height);
                var aspect = bw / (double)Math.Max(1, bh);
                if (aspect < 0.45 || aspect > 2.2)
                {
                    continue;
                }

                var fill = area / (double)(bw * bh);
                if (fill < 0.40)
                {
                    continue;
                }

                var cx = roiX + (int)Math.Round(centroids.Get<double>(label, 0));
                var cy = roiY + (int)Math.Round(centroids.Get<double>(label, 1));
                var rad = Math.Max(2, (int)Math.Ceiling(Math.Min(bw, bh) * 0.45));
                var innerRect = ClampedRect(cx, cy, rad, w, h);
                var outerRect = ClampedRect(cx, cy, Math.Max(6, rad * 3), w, h);

                using var preInner = new Mat(preRef, innerRect);
                using var postInner = new Mat(postRef, innerRect);
                using var preOuter = new Mat(preRef, outerRect);
                Cv2.MinMaxLoc(preInner, out double _, out double preMax);
                Cv2.MinMaxLoc(postInner, out double _, out double postMax);
                var outerMean = Cv2.Mean(preOuter).Val0;

                var drop = preMax - postMax;
                var contrast = preMax - outerMean;
                if (preMax < 55 || drop < 25 || contrast < 18)
                {
                    continue;
                }

                var series = new List<(double Ms, double Val)>();
                for (var i = 0; i < frames.Count; i++)
                {
                    var ms = frames[i].TimeMs - windowStartMs;
                    if (ms < searchStart || ms > searchEnd)
                    {
                        continue;
                    }

                    var val = MaxPatchBrightness(frames[i].Frame, innerRect, w, h);
                    series.Add((ms, val));
                }

                if (series.Count < 6)
                {
                    continue;
                }

                var threshold = postMax + drop * 0.55;
                var startPresent = 0;
                for (var i = 0; i < Math.Min(5, series.Count); i++)
                {
                    if (series[i].Val >= threshold)
                    {
                        startPresent++;
                    }
                }

                var endGone = 0;
                for (var i = Math.Max(0, series.Count - 5); i < series.Count; i++)
                {
                    if (series[i].Val < threshold)
                    {
                        endGone++;
                    }
                }

                if (startPresent < 3 || endGone < 3)
                {
                    continue;
                }

                // Scan forward to catch the exact first frame the ball leaves its spot,
                // ignoring any brief 5-20 ms bright spike when a white-taped clubhead/shaft sweeps across right afterward.
                var dropIdx = -1;
                for (var i = 1; i < series.Count - 2; i++)
                {
                    if (series[i - 1].Val >= threshold && series[i].Val < threshold)
                    {
                        var later = 0;
                        var gone = 0;
                        for (var j = i; j < series.Count; j++)
                        {
                            if (series[j].Ms >= series[i].Ms + 30)
                            {
                                later++;
                                if (series[j].Val < threshold)
                                {
                                    gone++;
                                }
                            }
                        }

                        if (later == 0 || gone >= later * 0.80)
                        {
                            dropIdx = i;
                            break;
                        }
                    }
                }

                if (dropIdx < 1)
                {
                    continue;
                }

                var lastPresentMs = series[dropIdx - 1].Ms;
                var firstGoneMs = series[dropIdx].Ms;
                var midMs = (lastPresentMs + firstGoneMs) * 0.5;
                var dtFromTrigger = Math.Abs(midMs - triggerMs);
                var score = drop * contrast * fill / (1.0 + dtFromTrigger / 80.0);

                if (best is null || score > best.Value.Score)
                {
                    best = new CameraHit(lastPresentMs, firstGoneMs, score, new Point(cx, cy));
                }
            }
        }

        return best;
    }

    private static Mat AverageGray(List<FrameRing.TimedFrame> frames, List<int> indices, int w, int h, int pickCount)
    {
        using var acc = new Mat(h, w, MatType.CV_32FC1, Scalar.All(0));
        using var grayBuf = new Mat();
        using var f32 = new Mat();
        var count = Math.Min(pickCount, indices.Count);
        for (var p = 0; p < count; p++)
        {
            var idx = indices[(int)((p + 0.5) * indices.Count / count)];
            var src = frames[idx].Frame;
            var gray = EnsureGray(src, grayBuf, w, h);
            gray.ConvertTo(f32, MatType.CV_32FC1);
            Cv2.Add(acc, f32, acc);
        }

        var result = new Mat();
        acc.ConvertTo(result, MatType.CV_8UC1, 1.0 / count);
        return result;
    }

    private static double MaxPatchBrightness(Mat frame, Rect rect, int expectedW, int expectedH)
    {
        if (frame.Width != expectedW || frame.Height != expectedH)
        {
            return 0;
        }

        using var patch = new Mat(frame, rect);
        if (patch.Channels() == 1)
        {
            Cv2.MinMaxLoc(patch, out double _, out double maxVal);
            return maxVal;
        }

        using var gray = new Mat();
        Cv2.CvtColor(patch, gray, patch.Channels() == 4 ? ColorConversionCodes.BGRA2GRAY : ColorConversionCodes.BGR2GRAY);
        Cv2.MinMaxLoc(gray, out double _, out double grayMax);
        return grayMax;
    }

    private static Mat EnsureGray(Mat src, Mat grayBuf, int expectedW, int expectedH)
    {
        if (src.Width != expectedW || src.Height != expectedH)
        {
            using var resized = new Mat();
            Cv2.Resize(src, resized, new Size(expectedW, expectedH));
            if (resized.Channels() == 1)
            {
                resized.CopyTo(grayBuf);
            }
            else
            {
                Cv2.CvtColor(resized, grayBuf, resized.Channels() == 4 ? ColorConversionCodes.BGRA2GRAY : ColorConversionCodes.BGR2GRAY);
            }

            return grayBuf;
        }

        if (src.Channels() == 1)
        {
            return src;
        }

        Cv2.CvtColor(src, grayBuf, src.Channels() == 4 ? ColorConversionCodes.BGRA2GRAY : ColorConversionCodes.BGR2GRAY);
        return grayBuf;
    }

    private static Rect ClampedRect(int cx, int cy, int rad, int w, int h)
    {
        var x = Math.Clamp(cx - rad, 0, w - 1);
        var y = Math.Clamp(cy - rad, 0, h - 1);
        var rw = Math.Min(rad * 2 + 1, w - x);
        var rh = Math.Min(rad * 2 + 1, h - y);
        return new Rect(x, y, rw, rh);
    }
}
