using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using SwingStudio.Capture;
using SwingStudio.Session;
using SwingStudio.Settings;

namespace SwingStudio;

public partial class MainWindow
{
    private enum TempoStep
    {
        Impact,
        Top,
        Start
    }

    private readonly TempoTonePlayer _tempoTones = new();
    private bool _tempoOpen;
    private bool _tempoHearEnabled;
    private bool _suppressTempoPreset;
    private TempoStep _tempoStep = TempoStep.Impact;
    private double? _tempoStartMs;
    private double? _tempoTopMs;
    private double? _tempoImpactMs;
    private double? _loadedContactMs;
    private bool _cueStartPlayed;
    private bool _cueHat1Played;
    private bool _cueHat2Played;
    private bool _cueTopPlayed;
    private bool _cueImpactPlayed;
    private bool _tempoPlayFromStart;
    private string? _tempoHint;

    private void InitializeTempo()
    {
        _suppressTempoPreset = true;
        TempoPresetList.ItemsSource = TourTempo.Presets;
        TempoPresetList.SelectedItem = TourTempo.Find(_settings.TempoPreset);
        _suppressTempoPreset = false;
        TempoTrackMarkers.SizeChanged += (_, _) => RedrawTempoMarkers();
        UpdateTempoControls();
    }

    private TourTempoPreset CurrentTempoPreset() =>
        TempoPresetList.SelectedItem as TourTempoPreset ?? TourTempo.Find(_settings.TempoPreset);

    private void TempoToggle_Click(object sender, RoutedEventArgs e) => ToggleTempoBar();

    private void ToggleTempoBar()
    {
        _tempoOpen = !_tempoOpen;
        TempoBar.Visibility = _tempoOpen ? Visibility.Visible : Visibility.Collapsed;
        _tempoHint = null;

        if (!_tempoOpen)
        {
            _tempoHearEnabled = false;
            _tempoTones.StopLoop();
        }
        else
        {
            _tempoTones.WarmUp();
            if (HasTake())
            {
                if (_drawTool is not null)
                {
                    ExitDrawMode();
                }

                if (TourTempo.Measure(_tempoStartMs, _tempoTopMs, _tempoImpactMs) is null)
                {
                    _tempoStep = _tempoImpactMs is null ? TempoStep.Impact : (_tempoTopMs is null ? TempoStep.Top : TempoStep.Start);
                    JumpToTempoStep(_tempoStep);
                }
                else if (_playing)
                {
                    PausePlayback();
                }
            }
        }

        UpdateTempoControls();
        RedrawTempoMarkers();
    }

    private void TempoPresetList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressTempoPreset || TempoPresetList.SelectedItem is not TourTempoPreset preset)
        {
            return;
        }

        _settings.TempoPreset = preset.Key;
        SettingsStore.Save(_settings);
        _tempoHint = null;
        if (_tempoTones.IsLooping)
        {
            _tempoTones.StartLoop(preset);
        }

        UpdateTempoControls();
        RedrawTempoMarkers();
    }

    private void TempoPreview_Click(object sender, RoutedEventArgs e)
    {
        _tempoHearEnabled = !_tempoHearEnabled;
        if (_tempoHearEnabled)
        {
            if (!_playing)
            {
                _tempoTones.StartLoop(CurrentTempoPreset());
            }
        }
        else
        {
            _tempoTones.StopLoop();
        }

        UpdateTempoControls();
    }

    private void SuspendTempoLoopForPlayback()
    {
        if (_tempoTones.IsLooping)
        {
            _tempoTones.StopLoop();
            UpdateTempoControls();
        }
    }

    private void ResumeTempoLoopIfEnabled()
    {
        if (_tempoHearEnabled && _tempoOpen && !_closing && !_suspended && !_playing && !_strikeActive && !_tempoTones.IsLooping)
        {
            _tempoTones.StartLoop(CurrentTempoPreset());
            UpdateTempoControls();
        }
    }

    private void TempoTones_Click(object sender, RoutedEventArgs e)
    {
        _settings.TempoTonesEnabled = !_settings.TempoTonesEnabled;
        SettingsStore.Save(_settings);
        UpdateTempoControls();
    }

    private void TempoStep_Click(object sender, RoutedEventArgs e)
    {
        if (!HasTake() || sender is not Button { Tag: string tag })
        {
            return;
        }

        _tempoHint = null;
        _tempoStep = tag switch
        {
            "top" => TempoStep.Top,
            "start" => TempoStep.Start,
            _ => TempoStep.Impact
        };
        JumpToTempoStep(_tempoStep);
        UpdateTempoControls();
        RedrawTempoMarkers();
    }

    private void TempoSet_Click(object sender, RoutedEventArgs e) => CommitActiveTempoStep();

    private void TempoClear_Click(object sender, RoutedEventArgs e)
    {
        _tempoStartMs = null;
        _tempoTopMs = null;
        _tempoImpactMs = null;
        _tempoHint = null;
        _tempoStep = TempoStep.Impact;
        PersistTempo();
        if (HasTake())
        {
            JumpToTempoStep(TempoStep.Impact);
        }

        UpdateTempoControls();
        RedrawTempoMarkers();
    }

    private void CommitActiveTempoStep()
    {
        if (!HasTake())
        {
            return;
        }

        if (_playing)
        {
            PausePlayback();
        }
        else if (!_showingTake)
        {
            PauseAtStart();
        }

        _tempoHint = null;
        var currentMs = DisplayedSessionTime();
        var preset = CurrentTempoPreset();

        switch (_tempoStep)
        {
            case TempoStep.Impact:
                _tempoImpactMs = currentMs;
                if (_tempoTopMs >= currentMs - 1)
                {
                    _tempoTopMs = null;
                    _tempoStartMs = null;
                }

                PersistTempo();
                if (_settings.TempoTonesEnabled)
                {
                    _tempoTones.Play(TempoCue.Impact);
                }

                _tempoStep = TempoStep.Top;
                SeekToSessionTime(Math.Max(0, currentMs - preset.DownMs));
                break;

            case TempoStep.Top:
            {
                var impactMs = EffectiveImpactMs();
                if (currentMs >= impactMs - 1)
                {
                    _tempoHint = "Top must be before Impact";
                    UpdateTempoControls();
                    return;
                }

                _tempoImpactMs ??= impactMs;
                _tempoTopMs = currentMs;
                if (_tempoStartMs >= currentMs - 1)
                {
                    _tempoStartMs = null;
                }

                PersistTempo();
                if (_settings.TempoTonesEnabled)
                {
                    _tempoTones.Play(TempoCue.Top);
                }

                _tempoStep = TempoStep.Start;
                var idealStart = TourTempo.IdealStartMs(currentMs, impactMs, preset);
                SeekToSessionTime(Math.Max(0, idealStart));
                break;
            }

            case TempoStep.Start:
            {
                var impactMs = EffectiveImpactMs();
                var topMs = _tempoTopMs ?? Math.Max(0, impactMs - preset.DownMs);
                if (currentMs >= topMs - 1)
                {
                    _tempoHint = "Start must be before Top";
                    UpdateTempoControls();
                    return;
                }

                _tempoImpactMs ??= impactMs;
                _tempoTopMs ??= topMs;
                _tempoStartMs = currentMs;
                _tempoPlayFromStart = true;
                PersistTempo();
                if (_settings.TempoTonesEnabled)
                {
                    _tempoTones.Play(TempoCue.Start);
                }

                break;
            }
        }

        UpdateTempoControls();
        RedrawTempoMarkers();
    }

    private void JumpToTempoStep(TempoStep step)
    {
        if (!HasTake())
        {
            return;
        }

        var preset = CurrentTempoPreset();
        var impactMs = EffectiveImpactMs();
        double targetMs = step switch
        {
            TempoStep.Impact => impactMs,
            TempoStep.Top => _tempoTopMs ?? Math.Max(0, impactMs - preset.DownMs),
            TempoStep.Start => _tempoStartMs ?? (_tempoTopMs is double top
                ? Math.Max(0, TourTempo.IdealStartMs(top, impactMs, preset))
                : Math.Max(0, impactMs - preset.TotalMs)),
            _ => impactMs
        };

        SeekToSessionTime(targetMs);
    }

    private void SeekToSessionTime(double sessionMs)
    {
        if (!HasTake())
        {
            return;
        }

        var clamped = Math.Clamp(sessionMs, 0, Math.Max(_takeLengthMs, 0));
        var times = FrameTimes();
        if (times.Count > 0)
        {
            var closest = times[0];
            var bestDistance = Math.Abs(closest - clamped);
            for (var i = 1; i < times.Count; i++)
            {
                var distance = Math.Abs(times[i] - clamped);
                if (distance < bestDistance)
                {
                    bestDistance = distance;
                    closest = times[i];
                }
            }

            clamped = closest;
        }

        _playing = false;
        _showingTake = true;
        _scrubbing = false;
        _playbackTimer.Stop();
        _playbackClock.Stop();
        _previousPlayheadMs = clamped;
        _playheadMs = clamped;
        StatusDetail.Text = PausedStatus;
        ShowCurrentFrame();
        ShowPlaybackControls();
    }

    private double EffectiveImpactMs()
    {
        if (_tempoImpactMs is double marked)
        {
            return Math.Clamp(marked, 0, Math.Max(_takeLengthMs, 1));
        }

        if (_loadedContactMs is double contact && contact > 0)
        {
            return Math.Clamp(contact, 0, Math.Max(_takeLengthMs, 1));
        }

        return Math.Clamp(_settings.SecondsBeforeImpact * 1000, 0, Math.Max(_takeLengthMs, 1));
    }

    private void LoadTempo(double? fallbackContactMs)
    {
        _tempoStartMs = null;
        _tempoTopMs = null;
        _tempoImpactMs = null;
        _loadedContactMs = fallbackContactMs;
        _tempoHint = null;
        _tempoStep = TempoStep.Impact;

        if (!string.IsNullOrEmpty(_loadedFolder) && SwingCatalog.ReadSession(_loadedFolder) is { } session)
        {
            _loadedContactMs = session.ContactMs ?? fallbackContactMs;
            _tempoStartMs = session.TempoStartMs;
            _tempoTopMs = session.TempoTopMs;
            _tempoImpactMs = session.TempoImpactMs;
        }

        UpdateTempoControls();
        RedrawTempoMarkers();
    }

    private void PersistTempo()
    {
        if (string.IsNullOrEmpty(_loadedFolder))
        {
            return;
        }

        try
        {
            SwingCatalog.SaveTempo(_loadedFolder, _tempoStartMs, _tempoTopMs, _tempoImpactMs);
        }
        catch (Exception ex)
        {
            Log.Error($"Saving tempo markers to {_loadedFolder} failed.", ex);
            StatusDetail.Text = ex.Message;
        }
    }

    private bool ShouldRestartFromBeginningOnPlay()
    {
        if (_tempoPlayFromStart)
        {
            _tempoPlayFromStart = false;
            return true;
        }

        if (!_tempoOpen)
        {
            return false;
        }

        return _playheadMs >= EffectiveImpactMs() - 10;
    }

    private void ResetPlaybackTempoCues(bool fromStart)
    {
        var playhead = fromStart ? 0d : _playheadMs;
        var (startMs, hat1Ms, hat2Ms, topMs, impactMs) = ActiveCueTimes();

        if (fromStart)
        {
            _cueStartPlayed = false;
            _cueHat1Played = false;
            _cueHat2Played = false;
            _cueTopPlayed = false;
            _cueImpactPlayed = false;
        }
        else
        {
            const double pastMarginMs = 25d;
            _cueStartPlayed = startMs is double s0 && s0 < playhead - pastMarginMs;
            _cueHat1Played = hat1Ms is double h10 && h10 < playhead - pastMarginMs;
            _cueHat2Played = hat2Ms is double h20 && h20 < playhead - pastMarginMs;
            _cueTopPlayed = topMs is double t0 && t0 < playhead - pastMarginMs;
            _cueImpactPlayed = impactMs is double i0 && i0 < playhead - pastMarginMs;
        }

        if (!_tempoOpen || !_settings.TempoTonesEnabled || !HasTake())
        {
            return;
        }

        Log.Info($"Tempo replay cues (fromStart={fromStart}, playhead={playhead:0.0} ms): start={startMs:0.0}, hat1={hat1Ms:0.0}, hat2={hat2Ms:0.0}, top={topMs:0.0}, impact={impactMs:0.0}.");
        _tempoTones.WarmUp();

        var immediateWindow = fromStart ? 1d : 5d;
        if (!_cueStartPlayed && startMs is double s && s <= playhead + immediateWindow)
        {
            _cueStartPlayed = true;
            _tempoTones.Play(TempoCue.Start);
        }

        if (!_cueHat1Played && hat1Ms is double h1 && h1 <= playhead + immediateWindow)
        {
            _cueHat1Played = true;
            _tempoTones.Play(TempoCue.HiHat);
        }

        if (!_cueHat2Played && hat2Ms is double h2 && h2 <= playhead + immediateWindow)
        {
            _cueHat2Played = true;
            _tempoTones.Play(TempoCue.HiHat);
        }

        if (!_cueTopPlayed && topMs is double t && t <= playhead + immediateWindow)
        {
            _cueTopPlayed = true;
            _tempoTones.Play(TempoCue.Top);
        }

        if (!_cueImpactPlayed && impactMs is double imp && imp <= playhead + immediateWindow)
        {
            _cueImpactPlayed = true;
            _tempoTones.Play(TempoCue.Impact);
        }
    }

    private void CheckPlaybackTempoCues(double previousMs, double currentMs)
    {
        if (!_tempoOpen || !_settings.TempoTonesEnabled || !HasTake() || currentMs <= previousMs)
        {
            return;
        }

        var (startMs, hat1Ms, hat2Ms, topMs, impactMs) = ActiveCueTimes();
        if (!_cueStartPlayed && startMs is double s && previousMs <= s && currentMs >= s)
        {
            _cueStartPlayed = true;
            _tempoTones.Play(TempoCue.Start);
        }

        if (!_cueHat1Played && hat1Ms is double h1 && previousMs <= h1 && currentMs >= h1)
        {
            _cueHat1Played = true;
            _tempoTones.Play(TempoCue.HiHat);
        }

        if (!_cueHat2Played && hat2Ms is double h2 && previousMs <= h2 && currentMs >= h2)
        {
            _cueHat2Played = true;
            _tempoTones.Play(TempoCue.HiHat);
        }

        if (!_cueTopPlayed && topMs is double t && previousMs <= t && currentMs >= t)
        {
            _cueTopPlayed = true;
            _tempoTones.Play(TempoCue.Top);
        }

        if (!_cueImpactPlayed && impactMs is double imp && previousMs <= imp && currentMs >= imp)
        {
            _cueImpactPlayed = true;
            _tempoTones.Play(TempoCue.Impact);
        }
    }

    private (double? StartMs, double? Hat1Ms, double? Hat2Ms, double? TopMs, double? ImpactMs) ActiveCueTimes()
    {
        var preset = CurrentTempoPreset();
        var subdivisions = Math.Max(1, (int)Math.Round(preset.TargetRatio));
        var impactMs = EffectiveImpactMs();

        double? topMs = _tempoTopMs is double markedTop && markedTop < impactMs
            ? markedTop
            : impactMs - preset.DownMs;
        if (topMs < 0)
        {
            topMs = null;
        }

        double? startMs;
        if (_tempoStartMs is double markedStart && topMs is double validTop && markedStart < validTop)
        {
            startMs = markedStart;
        }
        else if (topMs is double t)
        {
            var projected = _tempoTopMs is not null
                ? TourTempo.IdealStartMs(t, impactMs, preset)
                : impactMs - preset.TotalMs;
            startMs = projected >= 0 ? projected : null;
        }
        else
        {
            startMs = null;
        }

        double? hat1Ms = null;
        double? hat2Ms = null;
        if (startMs is double s && topMs is double top && top > s + 20)
        {
            var span = top - s;
            if (subdivisions >= 3)
            {
                hat1Ms = s + span / 3d;
                hat2Ms = s + span * 2d / 3d;
            }
            else if (subdivisions == 2)
            {
                hat1Ms = s + span / 2d;
            }
        }

        return (startMs, hat1Ms, hat2Ms, topMs, impactMs);
    }

    private void UpdateTempoControls()
    {
        if (_closing)
        {
            return;
        }

        var hasTake = HasTake();
        var preset = CurrentTempoPreset();
        var measured = TourTempo.Measure(_tempoStartMs, _tempoTopMs, _tempoImpactMs);

        TempoButton.Background = _tempoOpen
            ? new SolidColorBrush(Color.FromRgb(58, 44, 28))
            : Brushes.Transparent;
        TempoButton.BorderBrush = _tempoOpen
            ? (Brush)FindResource("ChromeOrange")
            : Brushes.Transparent;
        TempoButtonValue.Text = preset.Key;

        var hearOn = _tempoHearEnabled;
        TempoPreviewButton.Background = hearOn
            ? new SolidColorBrush(Color.FromRgb(61, 42, 20))
            : new SolidColorBrush(Color.FromRgb(35, 35, 35));
        TempoPreviewButton.BorderBrush = hearOn
            ? (Brush)FindResource("ChromeOrange")
            : new SolidColorBrush(Color.FromRgb(72, 72, 72));
        TempoPreviewLabel.Text = hearOn ? "Hear On" : "Hear";
        TempoPreviewLabel.Foreground = hearOn ? (Brush)FindResource("ChromeOrange") : new SolidColorBrush(Color.FromRgb(230, 230, 230));

        TempoImpactStep.IsEnabled = hasTake;
        TempoTopStep.IsEnabled = hasTake;
        TempoStartStep.IsEnabled = hasTake;
        TempoSetButton.IsEnabled = hasTake;
        TempoClearButton.IsEnabled = hasTake && (_tempoStartMs is not null || _tempoTopMs is not null || _tempoImpactMs is not null);

        TempoImpactText.Text = _tempoImpactMs is double imp
            ? string.Create(CultureInfo.InvariantCulture, $"① Impact {imp:0}ms")
            : "① Impact";
        TempoTopText.Text = _tempoTopMs is double top
            ? string.Create(CultureInfo.InvariantCulture, $"② Top {top:0}ms")
            : "② Top";
        TempoStartText.Text = _tempoStartMs is double start
            ? string.Create(CultureInfo.InvariantCulture, $"③ Start {start:0}ms")
            : "③ Start";

        StyleStepPill(TempoImpactStep, _tempoStep == TempoStep.Impact, _tempoImpactMs is not null, "#FF9A1F");
        StyleStepPill(TempoTopStep, _tempoStep == TempoStep.Top, _tempoTopMs is not null, "#5AC8FF");
        StyleStepPill(TempoStartStep, _tempoStep == TempoStep.Start, _tempoStartMs is not null, "#6FCF97");

        TempoSetLabel.Text = _tempoStep switch
        {
            TempoStep.Top => "Set Top",
            TempoStep.Start => "Set Start",
            _ => "Set Impact"
        };

        var tonesOn = _settings.TempoTonesEnabled;
        TempoTonesIcon.Text = tonesOn ? "\uE767" : "\uE74F";
        TempoTonesIcon.Foreground = tonesOn ? (Brush)FindResource("ChromeOrange") : new SolidColorBrush(Color.FromRgb(140, 140, 140));
        TempoTonesLabel.Text = tonesOn ? "Tones On" : "Tones Off";
        TempoTonesButton.BorderBrush = tonesOn ? (Brush)FindResource("ChromeOrange") : new SolidColorBrush(Color.FromRgb(72, 72, 72));

        if (!hasTake)
        {
            TempoReadout.Text = "Record or open a swing to measure tempo";
            TempoReadout.Foreground = new SolidColorBrush(Color.FromRgb(160, 160, 160));
            TempoDetail.Text = "";
            return;
        }

        if (_tempoHint is not null)
        {
            TempoReadout.Text = _tempoHint;
            TempoReadout.Foreground = new SolidColorBrush(Color.FromRgb(255, 154, 31));
            TempoDetail.Text = "";
            return;
        }

        if (measured is not null)
        {
            TempoReadout.Text = measured.ShortSummary;
            var diff = Math.Abs(measured.Ratio - preset.TargetRatio);
            TempoReadout.Foreground = diff <= 0.25
                ? new SolidColorBrush(Color.FromRgb(111, 207, 151))
                : diff <= 0.55
                    ? new SolidColorBrush(Color.FromRgb(255, 224, 138))
                    : new SolidColorBrush(Color.FromRgb(255, 154, 31));
            TempoDetail.Text = measured.MillisecondDetail;
            return;
        }

        TempoReadout.Foreground = new SolidColorBrush(Color.FromRgb(230, 230, 230));
        TempoReadout.Text = _tempoStep switch
        {
            TempoStep.Impact => "Nudge to impact (←/→), press Enter",
            TempoStep.Top => "Nudge to top of backswing (←/→), press Enter",
            _ => $"Jumped {preset.TargetRatio:0}:1 — nudge to takeaway, press Enter"
        };
        TempoDetail.Text = _tempoTopMs is double t && _tempoImpactMs is double i
            ? string.Create(CultureInfo.InvariantCulture, $"Downswing {i - t:0} ms ({(i - t) * 30d / 1000d:0.0} frames @ 30fps)")
            : $"Target {preset.DisplayLabel}";
    }

    private static void StyleStepPill(Button button, bool active, bool marked, string accentHex)
    {
        var accent = BrushFor(accentHex);
        if (active)
        {
            button.BorderBrush = accent;
            button.Background = new SolidColorBrush(Color.FromRgb(48, 48, 48));
            button.Foreground = Brushes.White;
        }
        else if (marked)
        {
            button.BorderBrush = accent;
            button.Background = new SolidColorBrush(Color.FromRgb(35, 35, 35));
            button.Foreground = accent;
        }
        else
        {
            button.BorderBrush = new SolidColorBrush(Color.FromRgb(72, 72, 72));
            button.Background = new SolidColorBrush(Color.FromRgb(35, 35, 35));
            button.Foreground = new SolidColorBrush(Color.FromRgb(200, 200, 200));
        }
    }

    private void RedrawTempoMarkers()
    {
        if (_closing)
        {
            return;
        }

        TempoTrackMarkers.Children.Clear();
        if (!HasTake() || _takeLengthMs <= 0)
        {
            return;
        }

        var hasAnyMark = _tempoStartMs is not null || _tempoTopMs is not null || _tempoImpactMs is not null;
        if (!_tempoOpen && !hasAnyMark)
        {
            return;
        }

        var width = TempoTrackMarkers.ActualWidth;
        var height = TempoTrackMarkers.ActualHeight;
        if (width <= 16 || height <= 2)
        {
            return;
        }

        var preset = CurrentTempoPreset();
        var impactMs = EffectiveImpactMs();

        // Subtle ghost ticks showing target Tour Tempo positions backwards from Impact (or 3:1/2:1 from marked Top).
        if (_tempoOpen)
        {
            if (_tempoTopMs is null)
            {
                var targetTop = impactMs - preset.DownMs;
                AddMarkerTick(targetTop, width, height, "#5AC8FF", dashed: true);
            }

            if (_tempoStartMs is null)
            {
                var targetStart = _tempoTopMs is double top
                    ? TourTempo.IdealStartMs(top, impactMs, preset)
                    : impactMs - preset.TotalMs;
                AddMarkerTick(targetStart, width, height, "#6FCF97", dashed: true);
            }
        }

        // Solid ticks for confirmed checkpoints (and default impact marker while Tempo bar is open).
        if (_tempoImpactMs is double markedImpact)
        {
            AddMarkerTick(markedImpact, width, height, "#FF9A1F", dashed: false);
        }
        else if (_tempoOpen)
        {
            AddMarkerTick(impactMs, width, height, "#FF9A1F", dashed: true);
        }

        if (_tempoTopMs is double markedTop)
        {
            AddMarkerTick(markedTop, width, height, "#5AC8FF", dashed: false);
        }

        if (_tempoStartMs is double markedStart)
        {
            AddMarkerTick(markedStart, width, height, "#6FCF97", dashed: false);
        }
    }

    private void AddMarkerTick(double sessionMs, double canvasWidth, double canvasHeight, string hex, bool dashed)
    {
        if (sessionMs < 0 || sessionMs > _takeLengthMs)
        {
            return;
        }

        const double thumbHalf = 7;
        var trackWidth = Math.Max(1, canvasWidth - thumbHalf * 2);
        var x = thumbHalf + (sessionMs / _takeLengthMs) * trackWidth;
        var line = new Line
        {
            X1 = x,
            X2 = x,
            Y1 = dashed ? 4 : 1,
            Y2 = dashed ? canvasHeight - 4 : canvasHeight - 1,
            Stroke = BrushFor(hex),
            StrokeThickness = dashed ? 1.5 : 2.5,
            Opacity = dashed ? 0.5 : 0.95
        };
        if (dashed)
        {
            line.StrokeDashArray = new DoubleCollection { 2, 2 };
        }

        TempoTrackMarkers.Children.Add(line);
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_closing || Keyboard.FocusedElement is TextBoxBase or ComboBox or ComboBoxItem)
        {
            return;
        }

        if (Keyboard.Modifiers != ModifierKeys.None)
        {
            return;
        }

        switch (e.Key)
        {
            case Key.Left when HasTake():
                StepFrame(-1);
                e.Handled = true;
                break;

            case Key.Right when HasTake():
                StepFrame(1);
                e.Handled = true;
                break;

            case Key.Space when HasTake():
                PlayPause_Click(this, new RoutedEventArgs());
                e.Handled = true;
                break;

            case Key.Enter when _tempoOpen && HasTake():
                CommitActiveTempoStep();
                e.Handled = true;
                break;

            case Key.T:
                ToggleTempoBar();
                e.Handled = true;
                break;
        }
    }
}
