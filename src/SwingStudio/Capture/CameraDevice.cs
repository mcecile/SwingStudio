namespace SwingStudio.Capture;

public enum CameraBackend
{
    DirectShow,
    Basler
}

public sealed record CameraDevice(
    int Index,
    string Name,
    string DevicePath,
    string? DisplayName = null,
    CameraBackend Backend = CameraBackend.DirectShow)
{
    public string Label => string.IsNullOrEmpty(DisplayName) ? Name : DisplayName;

    public override string ToString() => Label;
}
