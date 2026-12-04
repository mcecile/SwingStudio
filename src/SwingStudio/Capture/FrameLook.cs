using System.Runtime.InteropServices;
using OpenCvSharp;

namespace SwingStudio.Capture;

/// <summary>Grayscale shadow lift with a clean black floor and mild edge sharpening for IR MJPG frames.</summary>
public static class FrameLook
{
    public const double Gamma = 0.74;
    private const double BlackFloor = 8;
    private const double WhiteCeiling = 248;
    private const double SharpenAmount = 0.35;
    private const double SharpenSigma = 1.0;

    private static readonly Mat Lut = BuildLutMat(BlackFloor, WhiteCeiling, Gamma);

    public static Mat ApplyGray(Mat frame)
    {
        var lifted = new Mat();
        ApplyGray(frame, lifted);
        return lifted;
    }

    /// <summary>Fast single-pass LUT lift without Gaussian blur, safe to run on the UI playback thread.</summary>
    public static Mat ApplyGrayFast(Mat frame)
    {
        var lifted = new Mat();
        if (frame.Channels() == 1)
        {
            Cv2.LUT(frame, Lut, lifted);
        }
        else
        {
            using var gray = ToGray(frame);
            Cv2.LUT(gray, Lut, lifted);
        }

        return lifted;
    }

    public static void ApplyGray(Mat frame, Mat destination)
    {
        if (frame.Width >= 1000)
        {
            // Skip unsharp mask on high-res (e.g. 1280x800) ELP frames so high-gain sensor grain isn't amplified.
            if (frame.Channels() == 1)
            {
                Cv2.LUT(frame, Lut, destination);
            }
            else
            {
                using var gray = ToGray(frame);
                Cv2.LUT(gray, Lut, destination);
            }

            return;
        }

        using var lifted = new Mat();
        if (frame.Channels() == 1)
        {
            Cv2.LUT(frame, Lut, lifted);
        }
        else
        {
            using var gray = ToGray(frame);
            Cv2.LUT(gray, Lut, lifted);
        }

        using var blurred = new Mat();
        Cv2.GaussianBlur(lifted, blurred, new Size(0, 0), SharpenSigma);
        Cv2.AddWeighted(lifted, 1 + SharpenAmount, blurred, -SharpenAmount, 0, destination);
    }

    public static Mat ApplyBgr(Mat frame)
    {
        using var gray = ApplyGray(frame);
        var color = new Mat();
        Cv2.CvtColor(gray, color, ColorConversionCodes.GRAY2BGR);
        return color;
    }

    public static void ApplyBgr(Mat frame, Mat grayBuffer, Mat destination)
    {
        ApplyGray(frame, grayBuffer);
        Cv2.CvtColor(grayBuffer, destination, ColorConversionCodes.GRAY2BGR);
    }

    private static Mat ToGray(Mat frame)
    {
        if (frame.Channels() == 1)
        {
            return frame.Clone();
        }

        var gray = new Mat();
        Cv2.CvtColor(frame, gray, frame.Channels() == 4 ? ColorConversionCodes.BGRA2GRAY : ColorConversionCodes.BGR2GRAY);
        return gray;
    }

    private static Mat BuildLutMat(double blackFloor, double whiteCeiling, double gamma)
    {
        var bytes = BuildLut(blackFloor, whiteCeiling, gamma);
        var mat = new Mat(1, 256, MatType.CV_8UC1);
        Marshal.Copy(bytes, 0, mat.Data, bytes.Length);
        return mat;
    }

    private static byte[] BuildLut(double blackFloor, double whiteCeiling, double gamma)
    {
        var span = Math.Max(1, whiteCeiling - blackFloor);
        var bytes = new byte[256];
        for (var i = 0; i < bytes.Length; i++)
        {
            var normalized = Math.Clamp((i - blackFloor) / span, 0d, 1d);
            bytes[i] = (byte)Math.Clamp(Math.Round(255 * Math.Pow(normalized, gamma)), 0, 255);
        }

        return bytes;
    }
}
