using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using SwingStudio.Capture;
using SwingStudio.Session;
using SwingStudio.Settings;

namespace SwingStudio;

public partial class SettingsWindow : Window
{
    private sealed record CameraChoice(string? DevicePath, string? FriendlyName, string Label);

    private readonly AppSettings _settings;
    private readonly CalibrationHost? _calibration;
    private readonly IReadOnlyList<CameraDevice> _cameras;
    private bool _suppressCameraSelection;
    private string? _previousCameraAPath;
    private string? _previousCameraBPath;

    public SettingsWindow(AppSettings settings, CalibrationHost? calibration = null)
    {
        _settings = settings;
        _calibration = calibration;
        _cameras = CameraEnumerator.List();
        InitializeComponent();
        ThresholdSlider.Value = Math.Clamp(settings.TriggerThreshold, 0, 100);
        SelectTrigger(TriggerSources.Normalize(settings.TriggerSource));
        SecondsBefore.Text = settings.SecondsBeforeImpact.ToString("0.0", CultureInfo.InvariantCulture);
        SecondsAfter.Text = settings.SecondsAfterImpact.ToString("0.0", CultureInfo.InvariantCulture);
        ContactOffset.Text = Math.Clamp(settings.ContactOffsetMs, -500, 500).ToString(CultureInfo.InvariantCulture);
        SessionFolder.Text = settings.SessionFolder;
        SwingsToKeep.Text = Math.Clamp(settings.SwingsToKeep <= 0 ? 10 : settings.SwingsToKeep, 1, 50).ToString(CultureInfo.InvariantCulture);

        PopulateCameras(settings.CameraADevicePath, settings.CameraAFriendlyName, settings.CameraBDevicePath, settings.CameraBFriendlyName);
        PopulateCaptureModes(settings.CameraADevicePath, settings.CameraAFriendlyName,
            settings.CaptureWidth, settings.CaptureHeight, settings.CaptureFramesPerSecond, settings.CaptureFourCc);
    }

    private void PopulateCameras(string? pathA, string? nameA, string? pathB, string? nameB)
    {
        var choices = new List<CameraChoice> { new(null, null, "(None)") };
        foreach (var camera in _cameras)
        {
            choices.Add(new CameraChoice(camera.DevicePath, camera.Name, camera.Label));
        }

        AddDisconnectedChoiceIfNeeded(choices, pathA, nameA);
        AddDisconnectedChoiceIfNeeded(choices, pathB, nameB);

        _suppressCameraSelection = true;
        CameraAList.ItemsSource = choices;
        CameraBList.ItemsSource = choices.ToList();
        SelectCamera(CameraAList, pathA);
        var effectiveB = !string.IsNullOrEmpty(pathA) && string.Equals(pathA, pathB, StringComparison.OrdinalIgnoreCase)
            ? null
            : pathB;
        SelectCamera(CameraBList, effectiveB);
        _previousCameraAPath = SelectedCamera(CameraAList)?.DevicePath;
        _previousCameraBPath = SelectedCamera(CameraBList)?.DevicePath;
        _suppressCameraSelection = false;
    }

    private static void AddDisconnectedChoiceIfNeeded(List<CameraChoice> choices, string? path, string? friendlyName)
    {
        if (string.IsNullOrEmpty(path))
        {
            return;
        }

        if (choices.Any(choice => string.Equals(choice.DevicePath, path, StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        var display = string.IsNullOrWhiteSpace(friendlyName) ? "Saved camera" : friendlyName;
        choices.Add(new CameraChoice(path, friendlyName, $"{display} (disconnected)"));
    }

    private static void SelectCamera(ComboBox list, string? devicePath)
    {
        if (list.ItemsSource is not IEnumerable<CameraChoice> choices)
        {
            return;
        }

        var match = string.IsNullOrEmpty(devicePath)
            ? choices.FirstOrDefault(choice => choice.DevicePath is null)
            : choices.FirstOrDefault(choice => string.Equals(choice.DevicePath, devicePath, StringComparison.OrdinalIgnoreCase));
        list.SelectedItem = match ?? choices.FirstOrDefault();
    }

    private static CameraChoice? SelectedCamera(ComboBox list) => list.SelectedItem as CameraChoice;

    private void CameraAList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressCameraSelection || CameraBList is null)
        {
            return;
        }

        var chosenA = SelectedCamera(CameraAList);
        var currentB = SelectedCamera(CameraBList);
        if (!string.IsNullOrEmpty(chosenA?.DevicePath)
            && string.Equals(chosenA.DevicePath, currentB?.DevicePath, StringComparison.OrdinalIgnoreCase))
        {
            _suppressCameraSelection = true;
            SelectCamera(CameraBList, _previousCameraAPath);
            _suppressCameraSelection = false;
        }

        _previousCameraAPath = SelectedCamera(CameraAList)?.DevicePath;
        _previousCameraBPath = SelectedCamera(CameraBList)?.DevicePath;
        RefreshCaptureModesForSelectedCameraA();
    }

    private void CameraBList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressCameraSelection || CameraAList is null)
        {
            return;
        }

        var chosenB = SelectedCamera(CameraBList);
        var currentA = SelectedCamera(CameraAList);
        if (!string.IsNullOrEmpty(chosenB?.DevicePath)
            && string.Equals(chosenB.DevicePath, currentA?.DevicePath, StringComparison.OrdinalIgnoreCase))
        {
            _suppressCameraSelection = true;
            SelectCamera(CameraAList, _previousCameraBPath);
            _suppressCameraSelection = false;
            RefreshCaptureModesForSelectedCameraA();
        }

        _previousCameraAPath = SelectedCamera(CameraAList)?.DevicePath;
        _previousCameraBPath = SelectedCamera(CameraBList)?.DevicePath;
    }

    private void SwapCameras_Click(object sender, RoutedEventArgs e)
    {
        var pathA = SelectedCamera(CameraAList)?.DevicePath;
        var pathB = SelectedCamera(CameraBList)?.DevicePath;
        _suppressCameraSelection = true;
        SelectCamera(CameraAList, pathB);
        SelectCamera(CameraBList, pathA);
        _previousCameraAPath = SelectedCamera(CameraAList)?.DevicePath;
        _previousCameraBPath = SelectedCamera(CameraBList)?.DevicePath;
        _suppressCameraSelection = false;
        RefreshCaptureModesForSelectedCameraA();
    }

    private void RefreshCaptureModesForSelectedCameraA()
    {
        var selectedA = SelectedCamera(CameraAList);
        var currentMode = CaptureModeList.SelectedItem as CaptureMode;
        PopulateCaptureModes(
            selectedA?.DevicePath,
            selectedA?.FriendlyName,
            currentMode?.Width ?? _settings.CaptureWidth,
            currentMode?.Height ?? _settings.CaptureHeight,
            currentMode?.FramesPerSecond ?? _settings.CaptureFramesPerSecond,
            currentMode?.FourCc ?? _settings.CaptureFourCc);
    }

    private void PopulateCaptureModes(string? cameraAPath, string? cameraAName, int width, int height, double fps, string fourCc)
    {
        var offered = CameraModeLister.Recall(cameraAPath).ToList();
        var cameraReportedModes = offered.Count > 0;
        var selected = offered.FirstOrDefault(mode => mode.Matches(width, height, fps, fourCc));
        if (selected is null)
        {
            selected = new CaptureMode
            {
                Width = width,
                Height = height,
                FramesPerSecond = fps,
                FourCc = fourCc,
                IsSavedRequest = cameraReportedModes
            };
            offered.Insert(0, selected);
        }

        CaptureModeList.ItemsSource = offered;
        CaptureModeList.SelectedItem = selected;
        CaptureModeHint.Text = CaptureModeNote(cameraAPath, cameraAName, cameraReportedModes);
    }

    private static string CaptureModeNote(string? cameraAPath, string? cameraAName, bool cameraReportedModes)
    {
        if (string.IsNullOrEmpty(cameraAPath))
        {
            return "Assign Camera A to list its modes. Both cameras use the mode you pick.";
        }

        var name = string.IsNullOrEmpty(cameraAName) ? "Camera A" : cameraAName;
        return cameraReportedModes
            ? $"Modes from {name}. Both cameras use the mode you pick."
            : $"{name} has not reported its modes yet. Both cameras use the mode you pick.";
    }

    private void TriggerSourceList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ThresholdSlider is null || CalibrateButton is null || CalibrateHint is null)
        {
            return;
        }

        ApplyTriggerControls();
    }

    private void ApplyTriggerControls()
    {
        var launchMonitor = SelectedTrigger() == TriggerSources.LaunchMonitor;
        ThresholdSlider.IsEnabled = !launchMonitor;
        if (launchMonitor)
        {
            CalibrateButton.IsEnabled = false;
            CalibrateHint.Text = "ProTee VX Labs arms the take when the ball moves. Npcap must be installed.";
            return;
        }

        CalibrateButton.IsEnabled = _calibration?.HasMicrophone == true;
        CalibrateHint.Text = CalibrateButton.IsEnabled ? "3 swings; listens above 2 kHz" : "Choose a working microphone first.";
    }

    private void SelectTrigger(string source)
    {
        foreach (ComboBoxItem item in TriggerSourceList.Items)
        {
            if (item.Tag as string == source)
            {
                TriggerSourceList.SelectedItem = item;
                return;
            }
        }

        TriggerSourceList.SelectedIndex = 0;
    }

    private string SelectedTrigger() =>
        (TriggerSourceList.SelectedItem as ComboBoxItem)?.Tag as string ?? TriggerSources.Microphone;

    private void ThresholdSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (ThresholdValue is null)
        {
            return;
        }

        ThresholdValue.Text = ((int)Math.Round(e.NewValue)).ToString(CultureInfo.InvariantCulture);
    }

    private void Browse_Click(object sender, RoutedEventArgs e)
    {
        var current = SessionFolder.Text.Trim();
        var dialog = new OpenFolderDialog
        {
            Title = "Session folder",
            InitialDirectory = Directory.Exists(current)
                ? current
                : Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)
        };
        if (dialog.ShowDialog() == true)
        {
            SessionFolder.Text = dialog.FolderName;
        }
    }

    private void Calibrate_Click(object sender, RoutedEventArgs e)
    {
        if (_calibration is not { HasMicrophone: true })
        {
            return;
        }

        var folder = SessionFolder.Text.Trim();
        var window = new CalibrationWindow(_calibration, _settings, string.IsNullOrEmpty(folder) ? _settings.SessionFolder : folder) { Owner = this };
        if (window.ShowDialog() == true && window.ProposedThreshold is int threshold)
        {
            ThresholdSlider.Value = threshold;
        }
    }

    private void OpenLogFolder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(AppPaths.LogDirectory);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{AppPaths.LogDirectory}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Log.Warn("The log folder could not be opened.", ex);
            ShowInvalid(ex.Message);
        }
    }

    private void Ok_Click(object sender, RoutedEventArgs e)
    {
        if (!TryReadSeconds(SecondsBefore.Text, out var before))
        {
            ShowInvalid("Seconds before impact must be between 0.1 and 10.");
            return;
        }

        if (!TryReadSeconds(SecondsAfter.Text, out var after))
        {
            ShowInvalid("Seconds after impact must be between 0.1 and 10.");
            return;
        }

        if (!TryReadOffset(ContactOffset.Text, out var contactOffset))
        {
            ShowInvalid("Impact offset must be a whole number from -500 to 500 ms.");
            return;
        }

        if (!TryReadCount(SwingsToKeep.Text, out var swingsToKeep))
        {
            ShowInvalid("Swings to keep must be a whole number from 1 to 50.");
            return;
        }

        if (CaptureModeList.SelectedItem is not CaptureMode mode)
        {
            ShowInvalid("Choose a capture mode.");
            return;
        }

        string folder;
        try
        {
            folder = Path.GetFullPath(SessionFolder.Text.Trim());
            Directory.CreateDirectory(folder);
        }
        catch (Exception ex)
        {
            ShowInvalid(ex.Message);
            return;
        }

        var cameraA = SelectedCamera(CameraAList);
        var cameraB = SelectedCamera(CameraBList);
        if (!string.IsNullOrEmpty(cameraA?.DevicePath)
            && string.Equals(cameraA.DevicePath, cameraB?.DevicePath, StringComparison.OrdinalIgnoreCase))
        {
            ShowInvalid("Camera A and Camera B cannot use the same camera.");
            return;
        }

        _settings.CameraADevicePath = cameraA?.DevicePath;
        _settings.CameraAFriendlyName = cameraA?.FriendlyName;
        _settings.CameraBDevicePath = cameraB?.DevicePath;
        _settings.CameraBFriendlyName = cameraB?.FriendlyName;
        _settings.TriggerSource = TriggerSources.Normalize(SelectedTrigger());
        _settings.TriggerThreshold = (int)Math.Round(ThresholdSlider.Value);
        _settings.SecondsBeforeImpact = before;
        _settings.SecondsAfterImpact = after;
        _settings.ContactOffsetMs = contactOffset;
        _settings.CaptureWidth = mode.Width;
        _settings.CaptureHeight = mode.Height;
        _settings.CaptureFramesPerSecond = mode.FramesPerSecond;
        _settings.CaptureFourCc = mode.FourCc;
        _settings.SessionFolder = folder;
        _settings.SwingsToKeep = swingsToKeep;
        DialogResult = true;
    }

    private void SecondsBeforeUp_Click(object sender, RoutedEventArgs e) => StepSeconds(SecondsBefore, 0.1);

    private void SecondsBeforeDown_Click(object sender, RoutedEventArgs e) => StepSeconds(SecondsBefore, -0.1);

    private void SecondsAfterUp_Click(object sender, RoutedEventArgs e) => StepSeconds(SecondsAfter, 0.1);

    private void SecondsAfterDown_Click(object sender, RoutedEventArgs e) => StepSeconds(SecondsAfter, -0.1);

    private void ContactOffsetUp_Click(object sender, RoutedEventArgs e) => StepOffset(ContactOffset, 5);

    private void ContactOffsetDown_Click(object sender, RoutedEventArgs e) => StepOffset(ContactOffset, -5);

    private void SwingsToKeepUp_Click(object sender, RoutedEventArgs e) => StepCount(SwingsToKeep, 1);

    private void SwingsToKeepDown_Click(object sender, RoutedEventArgs e) => StepCount(SwingsToKeep, -1);

    private static void StepSeconds(TextBox box, double delta)
    {
        var trimmed = box.Text.Trim();
        var parsed = double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds)
            || double.TryParse(trimmed, NumberStyles.Float, CultureInfo.CurrentCulture, out seconds);
        if (!parsed)
        {
            seconds = 1;
        }

        seconds = Math.Clamp(Math.Round(seconds + delta, 1, MidpointRounding.AwayFromZero), 0.1, 10);
        box.Text = seconds.ToString("0.0", CultureInfo.InvariantCulture);
    }

    private static void StepCount(TextBox box, int delta)
    {
        var trimmed = box.Text.Trim();
        var parsed = int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var count)
            || int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.CurrentCulture, out count);
        if (!parsed)
        {
            count = 10;
        }

        box.Text = Math.Clamp(count + delta, 1, 50).ToString(CultureInfo.InvariantCulture);
    }

    private static void StepOffset(TextBox box, int delta)
    {
        var trimmed = box.Text.Trim();
        var parsed = int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var offset)
            || int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.CurrentCulture, out offset);
        if (!parsed)
        {
            offset = 0;
        }

        box.Text = Math.Clamp(offset + delta, -500, 500).ToString(CultureInfo.InvariantCulture);
    }

    private static bool TryReadOffset(string text, out int offset)
    {
        var trimmed = text.Trim();
        var parsed = int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out offset)
            || int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.CurrentCulture, out offset);
        return parsed && offset is >= -500 and <= 500;
    }

    private static bool TryReadCount(string text, out int count)
    {
        var trimmed = text.Trim();
        var parsed = int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out count)
            || int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.CurrentCulture, out count);
        return parsed && count is >= 1 and <= 50;
    }

    private static bool TryReadSeconds(string text, out double seconds)
    {
        var trimmed = text.Trim();
        var parsed = double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out seconds)
            || double.TryParse(trimmed, NumberStyles.Float, CultureInfo.CurrentCulture, out seconds);
        return parsed && seconds is >= 0.1 and <= 10;
    }

    private void ShowInvalid(string message)
    {
        MessageBox.Show(this, message, "Settings", MessageBoxButton.OK, MessageBoxImage.Information);
    }
}
