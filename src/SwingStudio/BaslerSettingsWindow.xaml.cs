using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using SwingStudio.Capture;

namespace SwingStudio;

public partial class BaslerSettingsWindow : Window
{
    private sealed record RoiPreset(int Width, int Height, string Label);

    private sealed record BinningChoice(int Factor, bool UseSum, string Label);

    private readonly Func<BaslerCameraSettingsPatch, Task<BaslerCameraSettingsSnapshot>> _applyLive;
    private readonly BaslerCameraSettingsSnapshot _initial;
    private readonly DispatcherTimer _applyTimer = new() { Interval = TimeSpan.FromMilliseconds(90) };
    private readonly List<RoiPreset> _presets = [];
    private readonly List<BinningChoice> _binningChoices = [];
    private BaslerCameraSettingsSnapshot _latest;
    private bool _suppress = true;
    private bool _applying;
    private bool _pendingApply;
    private bool _resetRoiOnNextApply;

    public BaslerCameraSettingsPatch? SavedPatch { get; private set; }

    public BaslerSettingsWindow(
        string cameraTitle,
        BaslerCameraSettingsSnapshot initial,
        Func<BaslerCameraSettingsPatch, Task<BaslerCameraSettingsSnapshot>> applyLive)
    {
        _initial = initial;
        _latest = initial;
        _applyLive = applyLive;
        InitializeComponent();
        CameraTitle.Text = cameraTitle;

        _applyTimer.Tick += async (_, _) =>
        {
            _applyTimer.Stop();
            await PushLivePatchAsync();
        };

        BuildBinningChoices(initial);
        BuildPresets(initial);
        PopulateControls(initial);
        Closing += async (_, _) =>
        {
            _applyTimer.Stop();
            if (DialogResult != true)
            {
                try
                {
                    await _applyLive(PatchFromSnapshot(_initial));
                }
                catch
                {
                }
            }
        };
    }

    private void BuildBinningChoices(BaslerCameraSettingsSnapshot snap)
    {
        _binningChoices.Clear();
        _binningChoices.Add(new BinningChoice(1, false, "Off — Full resolution (1×1)"));
        if (snap.CanBinning)
        {
            if (snap.CanSumBinning)
            {
                _binningChoices.Add(new BinningChoice(2, true, "2×2 Binning — Brighter (Sum, full view)"));
            }

            _binningChoices.Add(new BinningChoice(2, false, "2×2 Binning — Cleaner (Average, full view)"));
        }

        BinningModeList.ItemsSource = _binningChoices;
        BinningSection.Visibility = snap.CanBinning ? Visibility.Visible : Visibility.Collapsed;
    }

    private void BuildPresets(BaslerCameraSettingsSnapshot snap)
    {
        _presets.Clear();
        (int W, int H, string Tag)[] candidates =
        [
            (snap.SensorWidth, snap.SensorHeight, "Full view"),
            ((int)(snap.SensorWidth * 0.8), (int)(snap.SensorHeight * 0.8), "1.25x zoom"),
            ((int)(snap.SensorWidth * 0.67), (int)(snap.SensorHeight * 0.67), "1.5x zoom"),
            ((int)(snap.SensorWidth * 0.55), (int)(snap.SensorHeight * 0.55), "1.8x zoom")
        ];

        foreach (var (rawW, rawH, tag) in candidates)
        {
            var w = Align(rawW, snap.MinWidth, snap.SensorWidth, snap.WidthInc);
            var h = Align(rawH, snap.MinHeight, snap.SensorHeight, snap.HeightInc);
            if (_presets.Any(p => p.Width == w && p.Height == h))
            {
                continue;
            }

            _presets.Add(new RoiPreset(w, h, $"{w} × {h}  ({tag})"));
        }

        if (!_presets.Any(p => p.Width == snap.Width && p.Height == snap.Height))
        {
            _presets.Insert(0, new RoiPreset(snap.Width, snap.Height, $"{snap.Width} × {snap.Height}  (Current)"));
        }

        RoiPresetList.ItemsSource = null;
        RoiPresetList.ItemsSource = _presets;
    }

    private void PopulateControls(BaslerCameraSettingsSnapshot snap)
    {
        _suppress = true;
        ExposureSlider.Minimum = Math.Max(50, snap.MinExposureUs);
        ExposureSlider.Maximum = Math.Min(25000, Math.Max(snap.MaxExposureUs, snap.ExposureUs));
        ExposureSlider.Value = Math.Clamp(snap.ExposureUs, ExposureSlider.Minimum, ExposureSlider.Maximum);

        GainSlider.Minimum = snap.MinGainDb;
        GainSlider.Maximum = Math.Max(snap.MinGainDb + 1, snap.MaxGainDb);
        GainSlider.Value = Math.Clamp(snap.GainDb, GainSlider.Minimum, GainSlider.Maximum);

        GammaSection.Visibility = snap.CanGamma ? Visibility.Visible : Visibility.Collapsed;
        GammaSlider.Minimum = Math.Max(0.25, snap.MinGamma);
        GammaSlider.Maximum = Math.Min(1.50, Math.Max(snap.MaxGamma, snap.Gamma));
        GammaSlider.Value = Math.Clamp(snap.Gamma, GammaSlider.Minimum, GammaSlider.Maximum);

        var binMatch = _binningChoices.FirstOrDefault(b => b.Factor == snap.Binning && (b.Factor == 1 || b.UseSum == snap.BinningSum))
            ?? _binningChoices[0];
        BinningModeList.SelectedItem = binMatch;

        var match = _presets.FirstOrDefault(p => p.Width == snap.Width && p.Height == snap.Height) ?? _presets[0];
        RoiPresetList.SelectedItem = match;
        UpdateOffsetBounds(snap, match.Width, match.Height, snap.OffsetX, snap.OffsetY);

        ReverseXCheck.IsEnabled = snap.CanReverseX;
        ReverseXCheck.IsChecked = snap.ReverseX;
        ReverseYCheck.IsEnabled = snap.CanReverseY;
        ReverseYCheck.IsChecked = snap.ReverseY;

        UpdateLabels(snap.ResultingFrameRate);
        _suppress = false;
    }

    private void UpdateOffsetBounds(BaslerCameraSettingsSnapshot snap, int roiW, int roiH, int desiredX, int desiredY)
    {
        var maxX = Math.Max(0, snap.SensorWidth - roiW);
        var maxY = Math.Max(0, snap.SensorHeight - roiH);
        OffsetXSlider.Minimum = 0;
        OffsetXSlider.Maximum = maxX;
        OffsetXSlider.TickFrequency = snap.OffsetXInc;
        OffsetXSlider.IsEnabled = maxX > 0;
        OffsetXSlider.Value = Align(desiredX, 0, maxX, snap.OffsetXInc);

        OffsetYSlider.Minimum = 0;
        OffsetYSlider.Maximum = maxY;
        OffsetYSlider.TickFrequency = snap.OffsetYInc;
        OffsetYSlider.IsEnabled = maxY > 0;
        OffsetYSlider.Value = Align(desiredY, 0, maxY, snap.OffsetYInc);
    }

    private void UpdateLabels(double fps)
    {
        if (ExposureValue is null || GainValue is null || GammaValue is null || OffsetXValue is null || OffsetYValue is null || FpsReadout is null)
        {
            return;
        }

        ExposureValue.Text = string.Create(CultureInfo.InvariantCulture, $"{ExposureSlider.Value:0} µs ({ExposureSlider.Value / 1000.0:0.00} ms)");
        GainValue.Text = string.Create(CultureInfo.InvariantCulture, $"{GainSlider.Value:0.0} dB");
        GammaValue.Text = string.Create(CultureInfo.InvariantCulture, $"{GammaSlider.Value:0.00}");
        OffsetXValue.Text = string.Create(CultureInfo.InvariantCulture, $"{OffsetXSlider.Value:0} px");
        OffsetYValue.Text = string.Create(CultureInfo.InvariantCulture, $"{OffsetYSlider.Value:0} px");
        FpsReadout.Text = fps > 0 ? string.Create(CultureInfo.InvariantCulture, $"~{fps:0.0} fps") : "";
    }

    private BaslerCameraSettingsPatch CurrentPatch(bool resetRoi = false)
    {
        var bin = BinningModeList.SelectedItem as BinningChoice ?? _binningChoices[0];
        var preset = RoiPresetList.SelectedItem as RoiPreset ?? _presets[0];
        var maxX = Math.Max(0, _latest.SensorWidth - preset.Width);
        var maxY = Math.Max(0, _latest.SensorHeight - preset.Height);
        var offX = Align((int)Math.Round(OffsetXSlider.Value), 0, maxX, _latest.OffsetXInc);
        var offY = Align((int)Math.Round(OffsetYSlider.Value), 0, maxY, _latest.OffsetYInc);
        return new BaslerCameraSettingsPatch(
            Width: resetRoi ? 0 : preset.Width,
            Height: resetRoi ? 0 : preset.Height,
            OffsetX: resetRoi ? 0 : offX,
            OffsetY: resetRoi ? 0 : offY,
            ExposureUs: ExposureSlider.Value,
            GainDb: GainSlider.Value,
            Gamma: GammaSlider.Value,
            Binning: bin.Factor,
            BinningSum: bin.UseSum,
            ReverseX: ReverseXCheck.IsChecked == true,
            ReverseY: ReverseYCheck.IsChecked == true);
    }

    private static BaslerCameraSettingsPatch PatchFromSnapshot(BaslerCameraSettingsSnapshot snap) => new(
        Width: snap.Width,
        Height: snap.Height,
        OffsetX: snap.OffsetX,
        OffsetY: snap.OffsetY,
        ExposureUs: snap.ExposureUs,
        GainDb: snap.GainDb,
        Gamma: snap.Gamma,
        Binning: snap.Binning,
        BinningSum: snap.BinningSum,
        ReverseX: snap.ReverseX,
        ReverseY: snap.ReverseY);

    private void Control_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppress || ExposureValue is null)
        {
            return;
        }

        UpdateLabels(_latest.ResultingFrameRate);
        QueueLiveApply();
    }

    private void Check_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppress)
        {
            return;
        }

        QueueLiveApply();
    }

    private void BinningModeList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppress || BinningModeList.SelectedItem is not BinningChoice)
        {
            return;
        }

        _resetRoiOnNextApply = true;
        QueueLiveApply();
    }

    private void RoiPresetList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppress || RoiPresetList.SelectedItem is not RoiPreset preset)
        {
            return;
        }

        var prevCenterX = _latest.OffsetX + _latest.Width / 2;
        var prevCenterY = _latest.OffsetY + _latest.Height / 2;
        var newOffX = prevCenterX - preset.Width / 2;
        var newOffY = prevCenterY - preset.Height / 2;

        _suppress = true;
        UpdateOffsetBounds(_latest, preset.Width, preset.Height, newOffX, newOffY);
        UpdateLabels(_latest.ResultingFrameRate);
        _suppress = false;
        QueueLiveApply();
    }

    private void CenterRoi_Click(object sender, RoutedEventArgs e)
    {
        var preset = RoiPresetList.SelectedItem as RoiPreset ?? _presets[0];
        _suppress = true;
        UpdateOffsetBounds(_latest, preset.Width, preset.Height, (_latest.SensorWidth - preset.Width) / 2, (_latest.SensorHeight - preset.Height) / 2);
        UpdateLabels(_latest.ResultingFrameRate);
        _suppress = false;
        QueueLiveApply();
    }

    private void QueueLiveApply()
    {
        _applyTimer.Stop();
        _applyTimer.Start();
    }

    private async Task PushLivePatchAsync()
    {
        if (_applying)
        {
            _pendingApply = true;
            return;
        }

        _applying = true;
        try
        {
            do
            {
                _pendingApply = false;
                var resetRoi = _resetRoiOnNextApply;
                _resetRoiOnNextApply = false;
                var prevSensorW = _latest.SensorWidth;
                var prevSensorH = _latest.SensorHeight;
                var patch = CurrentPatch(resetRoi);
                var snap = await _applyLive(patch);
                _latest = snap;
                if (resetRoi || snap.SensorWidth != prevSensorW || snap.SensorHeight != prevSensorH)
                {
                    _suppress = true;
                    BuildPresets(snap);
                    var match = _presets.FirstOrDefault(p => p.Width == snap.Width && p.Height == snap.Height) ?? _presets[0];
                    RoiPresetList.SelectedItem = match;
                    UpdateOffsetBounds(snap, match.Width, match.Height, snap.OffsetX, snap.OffsetY);
                    _suppress = false;
                }

                UpdateLabels(snap.ResultingFrameRate);
            }
            while (_pendingApply);
        }
        catch (Exception ex)
        {
            Log.Warn($"Applying live Basler settings failed: {ex.Message}");
        }
        finally
        {
            _applying = false;
        }
    }

    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        _applyTimer.Stop();
        var resetRoi = _resetRoiOnNextApply;
        _resetRoiOnNextApply = false;
        var patch = CurrentPatch(resetRoi);
        try
        {
            _latest = await _applyLive(patch);
            SavedPatch = PatchFromSnapshot(_latest);
            DialogResult = true;
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Basler Camera Settings", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void Cancel_Click(object sender, RoutedEventArgs e)
    {
        _applyTimer.Stop();
        try
        {
            await _applyLive(PatchFromSnapshot(_initial));
        }
        catch
        {
        }

        DialogResult = false;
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
}
