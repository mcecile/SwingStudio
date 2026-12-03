namespace SwingStudio.Capture;

public sealed record CameraDevice(int Index, string Name, string DevicePath, string? DisplayName = null)
{
    public string Label => string.IsNullOrEmpty(DisplayName) ? Name : DisplayName;

    public override string ToString() => Label;
}
