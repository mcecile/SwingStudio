using System.Runtime.InteropServices;
using OpenCvSharp;

namespace SwingStudio.Capture;

/// <summary>Grayscale plus a shadow lift for IR MJPG frames. Used on display and save, not on the grab.</summary>
public static class FrameLook
{
    public const double Gamma = 0.72;

    private static readonly Mat Lut = BuildLutMat(Gamma);

    public static Mat ApplyGray(Mat frame)
    {
        var lifted = new Mat();
        ApplyGray(frame, lifted);
        return lifted;
    }

    public static void ApplyGray(Mat frame, Mat destination)
    {
        if (frame.Channels() == 1)
        {
            Cv2.LUT(frame, Lut, destination);
            return;
        }

        using var gray = ToGray(frame);
        Cv2.LUT(gray, Lut, destination);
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

    private static Mat BuildLutMat(double gamma)
    {
        var bytes = BuildLut(gamma);
        var mat = new Mat(1, 256, MatType.CV_8UC1);
        Marshal.Copy(bytes, 0, mat.Data, bytes.Length);
        return mat;
    }

    private static byte[] BuildLut(double gamma)
    {
        var bytes = new byte[256];
        for (var i = 0; i < bytes.Length; i++)
        {
            bytes[i] = (byte)Math.Clamp(Math.Round(255 * Math.Pow(i / 255d, gamma)), 0, 255);
        }

        return bytes;
    }
}
