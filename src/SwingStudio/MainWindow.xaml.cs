using System.Diagnostics;
using System.Globalization;
using System.Net.NetworkInformation;
using System.Reflection;
using System.Windows;
using Microsoft.Win32;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using SwingStudio.Capture;
using SwingStudio.Session;
using SwingStudio.Settings;

namespace SwingStudio;

public partial class MainWindow : Window
{
    private const double MinPaneShare = 0.15;
    private const double MaxPaneShare = 0.85;
    private static readonly string[] PlaybackSpeeds = ["1/4", "1/3", "1/2", "1/1"];

    private readonly AppSettings _settings;
    private const string ChooseMicrophoneStatus = "Choose a microphone.";
    private const string MicrophoneUnavailableStatus = "The microphone is not available.";
    private const string StrikeStatus = "Strike";
    private const string PausedStatus = "Paused";
    private const string WatchingLaunchMonitorStatus = "Watching ProTee VX Labs.";
    private const string NpcapMissingStatus = "Npcap is not installed.";
    private const string LaunchMonitorAdapterStatus = "ProTee VX Labs adapter not found.";
    private const string LaunchMonitorOpenStatus = "Could not open the ProTee VX Labs adapter.";

    private readonly CameraPreview _previewA;
    private readonly CameraPreview _previewB;
    private readonly MicrophoneLevelMeter _levelMeter = new();
    private readonly LaunchMonitorWatcher _launchMonitor = new();
    private readonly MonitorClock _clock = new();
    private readonly FrameRing _framesA = new();
    private readonly FrameRing _framesB = new();
    private readonly AudioRing _audio = new();
    private readonly DispatcherTimer _bufferTimer = new() { Interval = TimeSpan.FromMilliseconds(200) };
    private bool _playbackHooked;
    private readonly DispatcherTimer _resumeTimer = new() { Interval = TimeSpan.FromSeconds(5) };
    private readonly DispatcherTimer _resumeDelayTimer = new() { Interval = TimeSpan.FromSeconds(3) };
    private readonly DispatcherTimer _networkChangeTimer = new() { Interval = TimeSpan.FromSeconds(2) };
    private bool _suspended;
    private readonly DispatcherTimer _windowSaveTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private Int32Rect? _savedPixelBounds;
    private bool _waitingForMonitor;
    private bool _placingWindow;
    private bool _windowShown;
    private readonly Stopwatch _playbackClock = new();
    private IReadOnlyList<CameraDevice> _cameras = [];
    private bool _suppressSelection;
    private bool _suppressMicrophone;
    private bool _closing;
    private readonly object _strikeGate = new();
    private volatile bool _strikeActive;
    private volatile bool _saving;
    private bool _writing;
    private bool _opening;
    private readonly Queue<PendingTake> _pendingTakes = new();
    private bool _playing;
    private bool _showingTake;
    private bool _enhancePlaybackA = true;
    private bool _enhancePlaybackB = true;
    private int _takeSequence;
    private bool _sliderInternal;
    private bool _scrubbing;
    private string? _lastTakeFolder;
    private string? _loadedFolder;
    private string? _namingFolder;
    private bool _suppressSwingList;
    private int _replayIndex;
    private int _replayCount;
    private double _playheadMs;
    private double _previousPlayheadMs;
    private double _playbackStamp;
    private double _takeLengthMs;
    private double _playbackWindowStart;
    private FrameSlice? _playbackA;
    private FrameSlice? _playbackB;
    private int _shownA = -1;
    private int _shownB = -1;
    private double _strikeStartMs;
    private double _strikeEndMs;
    private bool _levelWasBelow = true;
    private volatile Action<byte[], NAudio.Wave.WaveFormat>? _audioTap;
    private double _audioClockMs;
    private bool _calibrating;
    private string? _launchMonitorStatus;
    private int _resumeAttempts;
    private int _restartAttempts;
    private bool _restartingCameras;
    private Stopwatch? _resumedAt;
    private bool _inUseDialogShown;
    private const int MaxStallReopens = 2;
    private static readonly TimeSpan StallReopenWindow = TimeSpan.FromMinutes(5);
    private readonly List<DateTime> _stallReopensA = [];
    private readonly List<DateTime> _stallReopensB = [];
    private bool _previewAFailed;
    private bool _previewBFailed;

    private bool IsLaunchMonitor => TriggerSources.IsLaunchMonitor(_settings.TriggerSource);

    public MainWindow()
    {
        _settings = SettingsStore.Load();
        InitializeComponent();
        AppVersion.Text = ProductVersion();
        Log.Info($"Settings: session folder {_settings.SessionFolder}, keep {NormalizedSwingsToKeep()} unsaved, capture {_settings.CaptureWidth}x{_settings.CaptureHeight} {_settings.CaptureFramesPerSecond:0.##} fps {_settings.CaptureFourCc}, trigger {TriggerSources.Normalize(_settings.TriggerSource)}, threshold {_settings.TriggerThreshold}, window {_settings.SecondsBeforeImpact:0.0} s before / {_settings.SecondsAfterImpact:0.0} s after.");
        _previewA = new CameraPreview("Camera A", Dispatcher, ShowFrameA, message => ShowPreviewError(true, message), () => OnCameraStalled(true));
        _previewB = new CameraPreview("Camera B", Dispatcher, ShowFrameB, message => ShowPreviewError(false, message), () => OnCameraStalled(false));
        _bufferTimer.Tick += (_, _) => ShowBufferStatus();
        _bufferTimer.Start();
        _resumeTimer.Tick += (_, _) => RetryResumeRecovery();
        _resumeDelayTimer.Tick += (_, _) => BeginResumeRecovery();
        _networkChangeTimer.Tick += (_, _) => OnNetworkSettled();
        NetworkChange.NetworkAddressChanged += OnNetworkAddressChanged;
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        CameraADraw.SizeChanged += (_, _) => RedrawDrawings();
        CameraBDraw.SizeChanged += (_, _) => RedrawDrawings();
        UpdateDrawButtons();
        PlaybackSlider.AddHandler(
            System.Windows.Controls.Primitives.Thumb.DragStartedEvent,
            new System.Windows.Controls.Primitives.DragStartedEventHandler((_, _) => _scrubbing = true));
        PlaybackSlider.AddHandler(
            System.Windows.Controls.Primitives.Thumb.DragCompletedEvent,
            new System.Windows.Controls.Primitives.DragCompletedEventHandler((_, _) => _scrubbing = false));
        PlaybackSlider.LostMouseCapture += (_, _) => _scrubbing = false;
        Loaded += (_, _) => PlayBrandSwoop();
        ShowTransport();
        InitializeTempo();
        ShowMicrophone();
        ApplyTriggerSource();
        RestoreLayout();
        RefreshCameras();
        ApplyPane(true);
        ApplyPane(false);
        SwingCatalog.Trim(_settings.SessionFolder, NormalizedSwingsToKeep());
        RefreshSwingList();
        Closing += (_, _) =>
        {
            _bufferTimer.Stop();
            StopPlaybackLoop();
            _resumeTimer.Stop();
            _resumeDelayTimer.Stop();
            _networkChangeTimer.Stop();
            NetworkChange.NetworkAddressChanged -= OnNetworkAddressChanged;
            SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
            _windowSaveTimer.Stop();
            SystemEvents.PowerModeChanged -= OnPowerModeChanged;
            _closing = true;
            _launchMonitor.Dispose();
            DisposePendingTakes();
            EndPlayback();
            _playbackA?.Dispose();
            _playbackB?.Dispose();
            _playbackA = null;
            _playbackB = null;
            _levelMeter.Dispose();
            _tempoTones.Dispose();
            _previewA.Dispose();
            _previewB.Dispose();
            _framesA.Dispose();
            _framesB.Dispose();
            _audio.Dispose();
            SaveLayout();
        };
    }

    private void RestoreLayout()
    {
        var share = Math.Clamp(_settings.LeftPaneShare, MinPaneShare, MaxPaneShare);
        LeftPaneColumn.Width = new GridLength(share, GridUnitType.Star);
        RightPaneColumn.Width = new GridLength(1 - share, GridUnitType.Star);

        if (string.IsNullOrWhiteSpace(_settings.PressurePlatePort))
        {
            RowSplitter.Visibility = Visibility.Collapsed;
            PressurePanel.Visibility = Visibility.Collapsed;
            PressureRow.MinHeight = 0;
            PressureRow.Height = new GridLength(0);
            CameraRow.Height = new GridLength(1, GridUnitType.Star);
        }
        else
        {
            var cameraRowShare = Math.Clamp(_settings.CameraRowShare, MinPaneShare, MaxPaneShare);
            CameraRow.Height = new GridLength(cameraRowShare, GridUnitType.Star);
            PressureRow.Height = new GridLength(1 - cameraRowShare, GridUnitType.Star);
        }

        var pressureShare = Math.Clamp(_settings.PressurePaneShare, MinPaneShare, MaxPaneShare);
        FootMapColumn.Width = new GridLength(pressureShare, GridUnitType.Star);
        WeightColumn.Width = new GridLength(1 - pressureShare, GridUnitType.Star);

        if (_settings.WindowWidth >= MinWidth)
        {
            Width = _settings.WindowWidth;
        }

        if (_settings.WindowHeight >= MinHeight)
        {
            Height = _settings.WindowHeight;
        }

        _savedPixelBounds = _settings.WindowPixelBounds is [var x, var y, var width, var height] && width > 0 && height > 0
            ? new Int32Rect(x, y, width, height)
            : null;
        if (_savedPixelBounds is { } bounds)
        {
            if (WindowPlacement.IsOnAMonitor(bounds))
            {
                WindowStartupLocation = WindowStartupLocation.Manual;
            }
            else
            {
                _waitingForMonitor = true;
                Log.Info("The monitor SwingStudio was last on is not connected. Starting on the main monitor until it appears.");
            }
        }
        else if (_settings.WindowLeft is double left && _settings.WindowTop is double top && IsOnScreen(left, top, Width, Height))
        {
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = left;
            Top = top;
        }

        if (_settings.WindowMaximized && !_waitingForMonitor)
        {
            WindowState = WindowState.Maximized;
        }

        SourceInitialized += (_, _) =>
        {
            if (_savedPixelBounds is { } saved && !_waitingForMonitor)
            {
                PlaceWindow(saved, false);

                // Placing a hidden window restores it, which WPF reports back as WindowState.Normal.
                if (_settings.WindowMaximized)
                {
                    WindowState = WindowState.Maximized;
                }
            }
        };
        ContentRendered += (_, _) => _windowShown = true;
        LocationChanged += (_, _) => OnWindowMoved();
        SizeChanged += (_, _) => QueueWindowSave();
        StateChanged += (_, _) => QueueWindowSave();
        _windowSaveTimer.Tick += (_, _) =>
        {
            _windowSaveTimer.Stop();
            SaveLayout();
        };
        SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
    }

    private void PlaceWindow(Int32Rect bounds, bool maximized)
    {
        _placingWindow = true;
        try
        {
            WindowPlacement.Apply(this, bounds, maximized);
        }
        finally
        {
            _placingWindow = false;
        }
    }

    private void OnWindowMoved()
    {
        if (_placingWindow || !_windowShown)
        {
            return;
        }

        // Windows also moves the window when monitors come and go; only a drag means the user chose a new spot.
        if (_waitingForMonitor && System.Windows.Input.Mouse.LeftButton == System.Windows.Input.MouseButtonState.Pressed)
        {
            _waitingForMonitor = false;
            Log.Info("The window was moved by hand; no longer waiting for the saved monitor.");
        }

        QueueWindowSave();
    }

    private void QueueWindowSave()
    {
        if (_closing || !_windowShown || _waitingForMonitor)
        {
            return;
        }

        _windowSaveTimer.Stop();
        _windowSaveTimer.Start();
    }

    private void OnDisplaySettingsChanged(object? sender, EventArgs e)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (_closing || !_waitingForMonitor || _savedPixelBounds is not { } bounds || !WindowPlacement.IsOnAMonitor(bounds))
            {
                return;
            }

            _waitingForMonitor = false;
            Log.Info("The saved monitor is connected again. Moving the window back.");
            PlaceWindow(bounds, _settings.WindowMaximized);
        });
    }

    private void PaneSplitter_DragCompleted(object sender, System.Windows.Controls.Primitives.DragCompletedEventArgs e)
    {
        SaveLayout();
    }

    private void SaveLayout()
    {
        var left = LeftPaneColumn.ActualWidth;
        var right = RightPaneColumn.ActualWidth;
        if (left > 0 && right > 0)
        {
            _settings.LeftPaneShare = Math.Clamp(left / (left + right), MinPaneShare, MaxPaneShare);
        }

        var cameras = CameraRow.ActualHeight;
        var pressure = PressureRow.ActualHeight;
        if (cameras > 0 && pressure > 0)
        {
            _settings.CameraRowShare = Math.Clamp(cameras / (cameras + pressure), MinPaneShare, MaxPaneShare);
        }

        var footMap = FootMapColumn.ActualWidth;
        var weight = WeightColumn.ActualWidth;
        if (footMap > 0 && weight > 0)
        {
            _settings.PressurePaneShare = Math.Clamp(footMap / (footMap + weight), MinPaneShare, MaxPaneShare);
        }

        // While the saved monitor is missing, the fallback spot on the main monitor must not replace it.
        if (!_waitingForMonitor && WindowState != WindowState.Minimized)
        {
            var bounds = WindowState == WindowState.Normal ? new Rect(Left, Top, Width, Height) : RestoreBounds;
            _settings.WindowLeft = bounds.Left;
            _settings.WindowTop = bounds.Top;
            _settings.WindowWidth = bounds.Width;
            _settings.WindowHeight = bounds.Height;
            _settings.WindowMaximized = WindowState == WindowState.Maximized;
            if (WindowPlacement.NormalBounds(this) is { } pixels)
            {
                _settings.WindowPixelBounds = [pixels.X, pixels.Y, pixels.Width, pixels.Height];
                _savedPixelBounds = pixels;
            }
        }

        SettingsStore.Save(_settings);
    }

    private void SaveSwing_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_loadedFolder) || SwingCatalog.ReadSession(_loadedFolder) is not SwingSession session)
        {
            StatusDetail.Text = _writing ? "Still finishing save — try again in a second." : "Nothing to save yet.";
            return;
        }

        var folder = _loadedFolder;
        var suggested = session.Saved && !string.IsNullOrWhiteSpace(session.Name)
            ? session.Name.Trim()
            : session.StartedAt.ToLocalTime().ToString("h:mm:ss tt", CultureInfo.CurrentCulture);
        var dialog = new NameSwingWindow(suggested) { Owner = this };
        _namingFolder = folder;
        try
        {
            if (dialog.ShowDialog() != true)
            {
                return;
            }

            SwingCatalog.SaveName(folder, dialog.SwingName);
            Log.Info($"Saved swing {System.IO.Path.GetFileName(folder)} as \"{dialog.SwingName}\".");
        }
        catch (Exception ex)
        {
            Log.Error($"Could not name swing {folder}.", ex);
            StatusDetail.Text = ex.Message;
            return;
        }
        finally
        {
            _namingFolder = null;
        }

        RefreshSwingList();
        var swingName = dialog.SwingName;
        var sessionRoot = _settings.SessionFolder;
        var latestSession = SwingCatalog.ReadSession(folder) ?? session;
        if (SwingCatalog.SameFolder(folder, _loadedFolder))
        {
            StatusDetail.Text = "Exporting side-by-side MP4…";
        }

        Task.Run(() =>
        {
            try
            {
                var exportedPath = SideBySideExporter.Export(folder, sessionRoot, latestSession, swingName);
                Dispatcher.BeginInvoke(() =>
                {
                    if (!_closing && SwingCatalog.SameFolder(folder, _loadedFolder))
                    {
                        StatusDetail.Text = $"Saved {System.IO.Path.GetFileName(exportedPath)}";
                    }
                });
            }
            catch (Exception ex)
            {
                Log.Error($"Exporting side-by-side MP4 for {folder} failed.", ex);
                Dispatcher.BeginInvoke(() =>
                {
                    if (!_closing && SwingCatalog.SameFolder(folder, _loadedFolder))
                    {
                        StatusDetail.Text = $"Saved swing (export failed: {ex.Message})";
                    }
                });
            }
        });
    }

    private void PlaybackSpeed_Click(object sender, RoutedEventArgs e)
    {
        var index = Array.IndexOf(PlaybackSpeeds, NormalizedPlaybackSpeed());
        _settings.PlaybackSpeed = PlaybackSpeeds[(index + 1) % PlaybackSpeeds.Length];
        SettingsStore.Save(_settings);
        ShowTransport();
    }

    private void Replay_Click(object sender, RoutedEventArgs e)
    {
        var replays = NormalizedReplayCount();
        _settings.ReplaysBeforeLive = replays >= 3 ? 1 : replays + 1;
        SettingsStore.Save(_settings);
        ShowTransport();
    }

    private void ShowMicrophone()
    {
        var microphones = MicrophoneEnumerator.List();
        _suppressMicrophone = true;
        MicrophoneList.Items.Clear();
        MicrophoneList.Items.Add(new MicrophoneChoice(null, "(None)", null));
        foreach (var microphone in microphones)
        {
            MicrophoneList.Items.Add(new MicrophoneChoice(microphone.Id, microphone.Name, microphone.Name));
        }

        var selected = MicrophoneList.Items.Cast<MicrophoneChoice>().FirstOrDefault(choice => choice.Id == _settings.MicrophoneDeviceId);
        if (selected is null && !string.IsNullOrEmpty(_settings.MicrophoneDeviceId))
        {
            var storedName = _settings.MicrophoneFriendlyName;
            var label = string.IsNullOrWhiteSpace(storedName) ? "Saved microphone (not connected)" : $"{storedName} (not connected)";
            selected = new MicrophoneChoice(_settings.MicrophoneDeviceId, label, storedName);
            MicrophoneList.Items.Add(selected);
        }

        MicrophoneList.SelectedItem = selected ?? MicrophoneList.Items[0];
        _suppressMicrophone = false;
        ApplyMicrophoneLevel();
    }

    private void MicrophoneList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressMicrophone || MicrophoneList.SelectedItem is not MicrophoneChoice choice)
        {
            return;
        }

        _settings.MicrophoneDeviceId = choice.Id;
        _settings.MicrophoneFriendlyName = choice.StoredName;
        SettingsStore.Save(_settings);
        ApplyMicrophoneLevel();
    }

    private void ApplyMicrophoneLevel()
    {
        if (IsLaunchMonitor)
        {
            _levelMeter.Stop();
            _audio.Clear();
            MicrophoneLevel.Value = 0;
            return;
        }

        var choice = MicrophoneList.SelectedItem as MicrophoneChoice;
        var deviceId = choice?.Id;
        if (string.IsNullOrEmpty(deviceId))
        {
            _levelMeter.Stop();
            _audio.Clear();
            MicrophoneLevel.Value = 0;
            SetMicrophoneStatus(ChooseMicrophoneStatus);
            return;
        }

        if (_levelMeter.DeviceId == deviceId)
        {
            return;
        }

        try
        {
            _audio.Clear();
            _levelMeter.Start(deviceId, level =>
            {
                if (_closing)
                {
                    return;
                }

                Dispatcher.BeginInvoke(() => OnMicrophoneLevel(level));
            }, (data, format) =>
            {
                var durationMs = format.SampleRate <= 0 || format.BlockAlign <= 0
                    ? 0
                    : data.Length / (double)format.BlockAlign / format.SampleRate * 1000;
                var nowMs = _clock.ElapsedMilliseconds;
                _audioClockMs = nowMs;
                _audio.Add(nowMs - durationMs, data, format, RetentionSeconds());
                _audioTap?.Invoke(data, format);
            });
            SetMicrophoneStatus(null);
        }
        catch (Exception ex)
        {
            Log.Error($"Microphone {choice?.Name} ({deviceId}) could not start.", ex);
            _levelMeter.Stop();
            _audio.Clear();
            MicrophoneLevel.Value = 0;
            SetMicrophoneStatus(MicrophoneUnavailableStatus);
        }
    }

    private void OnMicrophoneLevel(double level)
    {
        if (_closing)
        {
            return;
        }

        MicrophoneLevel.Value = level;
        var below = level < _settings.TriggerThreshold;
        if (_calibrating || IsLaunchMonitor || _strikeActive || _opening)
        {
            _levelWasBelow = below;
            return;
        }

        if (_levelWasBelow && !below)
        {
            var now = _audioClockMs;
            if (now <= 0)
            {
                now = _clock.ElapsedMilliseconds;
            }

            ArmStrike(now, $"level {level:0} crossed threshold {_settings.TriggerThreshold}.");
        }

        _levelWasBelow = below;
    }

    private void ArmStrike(double nowMs, string reason)
    {
        if (_closing || _calibrating || _strikeActive || _opening)
        {
            return;
        }

        if (_drawTool is not null)
        {
            ExitDrawMode();
        }

        if (_showingTake)
        {
            EndPlayback(resumeTempoLoop: false);
        }

        if (nowMs <= 0)
        {
            nowMs = _clock.ElapsedMilliseconds;
        }

        lock (_strikeGate)
        {
            _strikeStartMs = nowMs;
            _strikeEndMs = nowMs + Math.Max(0.1, _settings.SecondsAfterImpact) * 1000;
            _strikeActive = true;
        }

        Log.Info($"Strike: {reason}");
        StatusDetail.Text = StrikeStatus;
    }

    private void ApplyTriggerSource()
    {
        MicrophoneWidgets.Visibility = IsLaunchMonitor ? Visibility.Collapsed : Visibility.Visible;
        _launchMonitor.Stop();
        if (!IsLaunchMonitor)
        {
            _launchMonitorStatus = null;
            if (IsLaunchMonitorStatus(StatusDetail.Text))
            {
                StatusDetail.Text = "";
            }

            ApplyMicrophoneLevel();
            return;
        }

        _levelMeter.Stop();
        _audio.Clear();
        MicrophoneLevel.Value = 0;

        var state = _launchMonitor.Start(() =>
        {
            var seenAt = _clock.ElapsedMilliseconds;
            Dispatcher.BeginInvoke(() => ArmStrike(seenAt, "ProTee VX Labs shotTrigger."));
        });
        _launchMonitorStatus = StatusFor(state);
        if (!IsBusyStatus(StatusDetail.Text))
        {
            StatusDetail.Text = _launchMonitorStatus;
        }
    }

    private void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        if (_closing)
        {
            return;
        }

        if (e.Mode == PowerModes.Suspend)
        {
            Log.Info("The computer is entering sleep. Stopping capture.");
            // Windows keeps suspending once this handler returns, so the cameras must be released before then.
            if (Dispatcher.CheckAccess())
            {
                StopCaptureForSleep();
            }
            else
            {
                Dispatcher.Invoke(StopCaptureForSleep, DispatcherPriority.Send, CancellationToken.None, TimeSpan.FromSeconds(6));
            }

            return;
        }

        if (e.Mode == PowerModes.Resume)
        {
            Log.Info("The computer resumed from sleep.");
            Dispatcher.BeginInvoke(() =>
            {
                _suspended = false;
                _resumeDelayTimer.Stop();
                _resumeDelayTimer.Start();
            });
        }
    }

    private void OnNetworkAddressChanged(object? sender, EventArgs e)
    {
        Dispatcher.BeginInvoke(() =>
        {
            _networkChangeTimer.Stop();
            _networkChangeTimer.Start();
        });
    }

    private void OnNetworkSettled()
    {
        _networkChangeTimer.Stop();
        if (_closing || _suspended || !IsLaunchMonitor || _launchMonitorStatus == NpcapMissingStatus || !_launchMonitor.NeedsAdapterChange())
        {
            return;
        }

        Log.Info("The network changed. Choosing the ProTee VX Labs adapter again.");
        ApplyTriggerSource();
    }

    private void StopCaptureForSleep()
    {
        _suspended = true;
        _resumeDelayTimer.Stop();
        _resumeTimer.Stop();
        _resumedAt = null;
        var stoppedA = _previewA.Stop();
        var stoppedB = _previewB.Stop();
        _levelMeter.Stop();
        _tempoTones.Reset();
        _launchMonitor.Stop();
        Log.Info(stoppedA && stoppedB ? "Capture stopped for sleep." : "Capture did not fully stop before sleep.");
    }

    private void BeginResumeRecovery()
    {
        _resumeDelayTimer.Stop();
        if (_closing || _suspended)
        {
            return;
        }

        _resumeAttempts = 0;
        _restartAttempts = 0;
        _inUseDialogShown = false;
        _resumedAt = Stopwatch.StartNew();
        _resumeTimer.Stop();
        RecoverCapture();
        _resumeTimer.Start();
    }

    private void RetryResumeRecovery()
    {
        _resumeAttempts++;
        if (_closing || _suspended || _resumeAttempts > 5 || CaptureIsReady())
        {
            _resumeTimer.Stop();
            return;
        }

        Log.Info("Capture is not ready after sleep. Opening it again.");
        if (!CamerasReady())
        {
            RequestCameraRestart("The cameras were not ready after sleep.");
        }

        if (!IsLaunchMonitor && !string.IsNullOrEmpty(_settings.MicrophoneDeviceId) && string.IsNullOrEmpty(_levelMeter.DeviceId))
        {
            _levelMeter.Stop();
            _audio.Clear();
            ShowMicrophone();
        }

        if (_launchMonitorStatus is LaunchMonitorAdapterStatus or LaunchMonitorOpenStatus)
        {
            ApplyTriggerSource();
        }
    }

    private bool CamerasReady()
    {
        if (!string.IsNullOrEmpty(_settings.CameraADevicePath) && (_previewAFailed || !_cameras.Any(camera => camera.DevicePath == _settings.CameraADevicePath)))
        {
            return false;
        }

        return string.IsNullOrEmpty(_settings.CameraBDevicePath) || (!_previewBFailed && _cameras.Any(camera => camera.DevicePath == _settings.CameraBDevicePath));
    }

    private bool CaptureIsReady()
    {
        if (!CamerasReady())
        {
            return false;
        }

        if (!IsLaunchMonitor && !string.IsNullOrEmpty(_settings.MicrophoneDeviceId) && string.IsNullOrEmpty(_levelMeter.DeviceId))
        {
            return false;
        }

        return _launchMonitorStatus is not LaunchMonitorAdapterStatus and not LaunchMonitorOpenStatus;
    }

    private void RecoverCapture()
    {
        if (_showingTake)
        {
            EndPlayback(resumeTempoLoop: false);
        }

        lock (_strikeGate)
        {
            _strikeActive = false;
        }

        if (StatusDetail.Text == StrikeStatus)
        {
            StatusDetail.Text = "";
        }

        _levelMeter.Stop();
        _audio.Clear();
        if (!IsLaunchMonitor)
        {
            ShowMicrophone();
        }

        ApplyTriggerSource();
        RequestCameraRestart("Reopening the cameras after sleep.");
    }

    private void OnCameraStalled(bool isA)
    {
        if (_closing || _suspended || _inUseDialogShown || _restartingCameras)
        {
            return;
        }

        if (_resumedAt is { Elapsed.TotalSeconds: < 15 })
        {
            Log.Info("A camera reported a low frame rate during sleep recovery; suppressing warning dialog.");
            return;
        }

        var label = isA ? "Camera A" : "Camera B";
        var reopens = isA ? _stallReopensA : _stallReopensB;
        var now = DateTime.UtcNow;
        reopens.RemoveAll(time => now - time > StallReopenWindow);
        if (reopens.Count < MaxStallReopens)
        {
            reopens.Add(now);
            Log.Warn($"{label} stalled. Reopening it ({reopens.Count} of {MaxStallReopens} in {StallReopenWindow.TotalMinutes:0} minutes).");
            StatusDetail.Text = $"Reopening {label}…";
            ApplyPane(isA);
            return;
        }

        Log.Warn($"{label} stalled again after {MaxStallReopens} reopens.");
        _inUseDialogShown = true;
        var pathA = _settings.CameraADevicePath;
        var pathB = _settings.CameraBDevicePath;
        Task.Run(() =>
        {
            var occupants = new Dictionary<int, CameraOccupant>();
            foreach (var occupant in CameraOccupants.Find(pathA))
            {
                occupants[occupant.ProcessId] = occupant;
            }

            if (!string.Equals(pathA, pathB, StringComparison.OrdinalIgnoreCase))
            {
                foreach (var occupant in CameraOccupants.Find(pathB))
                {
                    occupants[occupant.ProcessId] = occupant;
                }
            }

            Dispatcher.BeginInvoke(() => ShowCameraInUse(occupants.Values.ToList()));
        });
    }

    private void ShowCameraInUse(IReadOnlyList<CameraOccupant> occupants)
    {
        if (_closing)
        {
            return;
        }

        string message;
        if (occupants.Count > 0)
        {
            var names = string.Join(", ", occupants.Select(occupant => occupant.Name));
            Log.Warn($"The cameras are already open in {names}.");
            message = occupants.Count == 1
                ? $"{occupants[0].Name} already has these cameras. Close that app, then reopen SwingStudio."
                : $"{names} already have these cameras. Close those apps, then reopen SwingStudio.";
            StatusDetail.Text = occupants.Count == 1
                ? $"{occupants[0].Name} already has the cameras."
                : "Another app already has the cameras.";
        }
        else
        {
            Log.Warn("The cameras stayed at a low frame rate. No other app was found using them.");
            message = "The cameras are only delivering about 1 frame per second. Another app may already have them. Close ProTee Labs swing cameras if they are still assigned, then reopen SwingStudio.";
            StatusDetail.Text = "The cameras stayed at a low frame rate.";
        }

        MessageBox.Show(this, message, "SwingStudio", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    private void RequestCameraRestart(string reason)
    {
        if (_closing || _suspended || _restartingCameras)
        {
            return;
        }

        if (_restartAttempts >= 2)
        {
            if (_resumedAt is { Elapsed.TotalSeconds: < 15 })
            {
                Log.Info($"Cameras still initializing after sleep: {reason}");
                return;
            }

            StatusDetail.Text = "The cameras stayed at a low frame rate.";
            return;
        }

        _restartAttempts++;
        _restartingCameras = true;
        Log.Info(reason);
        RestartCameras();
    }

    private void RestartCameras()
    {
        var canRestartDevice = CameraDeviceRestart.CanRestart();
        if (canRestartDevice)
        {
            _previewA.Stop();
            _previewB.Stop();
        }
        else
        {
            _previewA.BeginStop();
            _previewB.BeginStop();
        }

        StatusDetail.Text = "Restarting cameras…";
        var pathA = _settings.CameraADevicePath;
        var pathB = _settings.CameraBDevicePath;
        var nameA = _settings.CameraAFriendlyName;
        var nameB = _settings.CameraBFriendlyName;
        Task.Run(() =>
        {
            var restarted = false;
            if (canRestartDevice)
            {
                if (!string.IsNullOrEmpty(pathA))
                {
                    restarted = CameraDeviceRestart.Restart(pathA) is not null;
                }

                if (!string.IsNullOrEmpty(pathB) && !string.Equals(pathA, pathB, StringComparison.OrdinalIgnoreCase))
                {
                    restarted |= CameraDeviceRestart.Restart(pathB) is not null;
                }

                Thread.Sleep(1000);
            }

            var found = false;
            for (var attempt = 0; attempt < 20 && !_closing; attempt++)
            {
                var cameras = CameraEnumerator.List();
                var readyA = string.IsNullOrEmpty(pathA)
                    || cameras.Any(camera => string.Equals(camera.DevicePath, pathA, StringComparison.OrdinalIgnoreCase))
                    || FindMovedCamera(cameras, pathA, nameA, pathB) is not null;
                var readyB = string.IsNullOrEmpty(pathB)
                    || cameras.Any(camera => string.Equals(camera.DevicePath, pathB, StringComparison.OrdinalIgnoreCase))
                    || FindMovedCamera(cameras, pathB, nameB, pathA) is not null;
                if (readyA && readyB)
                {
                    found = true;
                    break;
                }

                Thread.Sleep(500);
            }

            Dispatcher.BeginInvoke(() => FinishCameraRestart(found, restarted, canRestartDevice));
        });
    }

    private void FinishCameraRestart(bool found, bool restarted, bool attemptedDeviceRestart)
    {
        _restartingCameras = false;
        if (_closing || _suspended)
        {
            return;
        }

        if (attemptedDeviceRestart && !restarted)
        {
            Log.Warn("Windows would not restart the cameras.");
            StatusDetail.Text = "Windows would not restart the cameras.";
        }
        else if (!found)
        {
            Log.Warn("The cameras did not come back after a restart.");
        }
        else if (StatusDetail.Text is "Restarting cameras…" or "The cameras stayed at a low frame rate.")
        {
            StatusDetail.Text = "";
        }

        RefreshCameras();
        ApplyPane(true);
        ApplyPane(false);
    }

    private double RetentionSeconds()
    {
        double strikeStartMs;
        lock (_strikeGate)
        {
            if (!_strikeActive)
            {
                return _settings.SecondsBeforeImpact;
            }

            strikeStartMs = _strikeStartMs;
        }

        var elapsed = (_clock.ElapsedMilliseconds - strikeStartMs) / 1000;
        return _settings.SecondsBeforeImpact + Math.Max(0, elapsed);
    }

    private void ShowBufferStatus()
    {
        if (_closing || StatusDetail.Text is ChooseMicrophoneStatus or MicrophoneUnavailableStatus)
        {
            return;
        }

        if (_launchMonitorStatus is not null && _launchMonitorStatus != WatchingLaunchMonitorStatus)
        {
            return;
        }

        double strikeEndMs;
        bool strikeActive;
        lock (_strikeGate)
        {
            strikeActive = _strikeActive;
            strikeEndMs = _strikeEndMs;
        }

        if (strikeActive)
        {
            if (_clock.ElapsedMilliseconds < strikeEndMs)
            {
                return;
            }

            BeginSave();
            return;
        }

        var windowMs = Math.Max(0.1, _settings.SecondsBeforeImpact) * 1000;
        var now = _clock.ElapsedMilliseconds;
        double? span = null;
        if (!string.IsNullOrEmpty(_settings.CameraADevicePath))
        {
            span = _framesA.SpanMilliseconds(now, windowMs);
        }

        if (!string.IsNullOrEmpty(_settings.CameraBDevicePath))
        {
            var other = _framesB.SpanMilliseconds(now, windowMs);
            span = span is null ? other : Math.Min(span.Value, other);
        }

        if (span is null)
        {
            if (IsBufferStatus(StatusDetail.Text))
            {
                StatusDetail.Text = "";
            }

            ShowLaunchMonitorIdle();
            return;
        }

        if (StatusDetail.Text.Length > 0 && !IsBufferStatus(StatusDetail.Text) && StatusDetail.Text != WatchingLaunchMonitorStatus)
        {
            return;
        }

        if (_launchMonitorStatus == WatchingLaunchMonitorStatus)
        {
            StatusDetail.Text = WatchingLaunchMonitorStatus;
            return;
        }

        var seconds = span.Value / 1000;
        StatusDetail.Text = "Buffer " + seconds.ToString("0.0", CultureInfo.InvariantCulture) + " s";
    }

    private void BeginSave()
    {
        double strikeStartMs;
        double strikeEndMs;
        lock (_strikeGate)
        {
            strikeStartMs = _strikeStartMs;
            strikeEndMs = _strikeEndMs;
        }

        var windowStart = strikeStartMs - Math.Max(0.1, _settings.SecondsBeforeImpact) * 1000;
        var windowEnd = strikeEndMs;
        var triggerMs = strikeStartMs - windowStart;
        var triggerThreshold = _settings.TriggerThreshold;
        var keep = NormalizedSwingsToKeep();
        var sessionRoot = _settings.SessionFolder;
        var framesA = _framesA.Slice(windowStart, windowEnd);
        var framesB = string.IsNullOrEmpty(_settings.CameraBDevicePath) ? new FrameSlice() : _framesB.Slice(windowStart, windowEnd);
        var audio = _audio.Slice(windowStart, windowEnd);
        var session = new SwingSession
        {
            StartedAt = DateTimeOffset.Now - TimeSpan.FromMilliseconds(Math.Max(0, windowEnd - windowStart)),
            CameraADevicePath = _settings.CameraADevicePath,
            CameraBDevicePath = _settings.CameraBDevicePath,
            RequestedMode = new CaptureMode
            {
                Width = _settings.CaptureWidth,
                Height = _settings.CaptureHeight,
                FramesPerSecond = _settings.CaptureFramesPerSecond,
                FourCc = _settings.CaptureFourCc
            },
            MicrophoneDeviceId = IsLaunchMonitor ? null : _settings.MicrophoneDeviceId,
            SessionRoot = _settings.SessionFolder
        };

        lock (_strikeGate)
        {
            _strikeActive = false;
        }

        var takeSequence = ++_takeSequence;
        var pending = new PendingTake
        {
            Sequence = takeSequence,
            Session = session,
            FramesA = framesA,
            FramesB = framesB,
            Audio = audio,
            WindowStart = windowStart,
            TriggerMs = triggerMs,
            TriggerThreshold = triggerThreshold,
            Keep = keep,
            SessionRoot = sessionRoot
        };
        var enhanceA = !BaslerCameras.IsBaslerPath(session.CameraADevicePath);
        var enhanceB = !BaslerCameras.IsBaslerPath(session.CameraBDevicePath);

        Log.Info($"Saving take: {framesA.Frames.Count} Camera A frames, {framesB.Frames.Count} Camera B frames, {audio.Packets.Count} audio packets, {(windowEnd - windowStart) / 1000:0.00} s window.");

        // Resolve visual/audio impact time and sync per-camera latency (~50-80 ms) before retaining playback slices,
        // so auto-replay starts immediately in sync while MP4 encoding runs in the background.
        Task.Run(() =>
        {
            try
            {
                TakeWriter.ResolveContact(session, framesA, framesB, audio, windowStart, triggerMs, triggerThreshold);
                pending.ContactResolved = true;
            }
            catch (Exception ex)
            {
                Log.Warn("Pre-replay contact resolution failed.", ex);
            }

            var playA = framesA.Retain();
            var playB = framesB.Retain();

            Dispatcher.BeginInvoke(() =>
            {
                if (_closing)
                {
                    playA.Dispose();
                    playB.Dispose();
                    pending.DisposeFrames();
                    return;
                }

                _pendingTakes.Enqueue(pending);
                WriteNextTake();

                if (_strikeActive || takeSequence != _takeSequence)
                {
                    playA.Dispose();
                    playB.Dispose();
                    return;
                }

                // Clear loaded folder until FinishWrite writes manifest.json, while starting replay immediately.
                _loadedFolder = null;
                LoadDrawings();
                LoadTempo(session.ContactMs);
                StartPlayback(playA, playB, windowStart, enhanceA, enhanceB);
            });
        });
    }

    private void WriteNextTake()
    {
        if (_writing || _pendingTakes.Count == 0)
        {
            return;
        }

        var pending = _pendingTakes.Dequeue();
        _writing = true;
        var writerThread = new Thread(() =>
        {
            try
            {
                var timer = Stopwatch.StartNew();
                TakeWriter.Write(pending.Session, pending.FramesA, pending.FramesB, pending.Audio, pending.WindowStart, pending.TriggerMs, pending.TriggerThreshold, pending.ContactResolved);
                Log.Info($"Saved take {System.IO.Path.GetFileName(pending.Session.FolderPath)} in {timer.ElapsedMilliseconds} ms: contact {pending.Session.ContactMs:0.0} ms, trigger {pending.TriggerMs:0.0} ms.");
                SwingCatalog.Trim(pending.SessionRoot, pending.Keep, pending.Session.FolderPath, _namingFolder);
                Dispatcher.BeginInvoke(() => FinishWrite(pending, null));
            }
            catch (Exception ex)
            {
                Log.Error($"Saving take {pending.Session.FolderPath} failed.", ex);
                Dispatcher.BeginInvoke(() => FinishWrite(pending, ex));
            }
        })
        {
            IsBackground = true,
            Name = "TakeWriter",
            Priority = ThreadPriority.BelowNormal
        };
        writerThread.Start();
    }

    private void FinishWrite(PendingTake pending, Exception? error)
    {
        _writing = false;
        pending.DisposeFrames();

        if (_closing)
        {
            DisposePendingTakes();
            _saving = false;
            return;
        }

        if (error is not null)
        {
            if (_pendingTakes.Count == 0)
            {
                _saving = false;
                if (!_strikeActive && !_showingTake)
                {
                    StatusDetail.Text = error.Message;
                }

                return;
            }

            WriteNextTake();
            return;
        }

        _lastTakeFolder = pending.Session.FolderPath;
        if (pending.Sequence == _takeSequence && _loadedFolder is null)
        {
            _loadedFolder = pending.Session.FolderPath;
            LoadDrawings();
        }

        RefreshSwingList();
        if (_pendingTakes.Count > 0)
        {
            WriteNextTake();
        }
        else
        {
            _saving = false;
        }
    }

    private void DisposePendingTakes()
    {
        while (_pendingTakes.Count > 0)
        {
            _pendingTakes.Dequeue().DisposeFrames();
        }
    }

    private void StartPlayback(FrameSlice framesA, FrameSlice framesB, double windowStart, bool enhanceA = true, bool enhanceB = true)
    {
        if (!HoldFrames(framesA, framesB, windowStart, enhanceA, enhanceB))
        {
            _saving = false;
            StatusDetail.Text = "";
            return;
        }

        _saving = false;
        ResumePlayback(fromStart: true);
    }

    private bool HoldFrames(FrameSlice framesA, FrameSlice framesB, double windowStart, bool enhanceA = true, bool enhanceB = true)
    {
        var length = TakeLength(framesA, framesB, windowStart);
        if (length <= 0)
        {
            framesA.Dispose();
            framesB.Dispose();
            return false;
        }

        if (!ReferenceEquals(_playbackA, framesA))
        {
            _playbackA?.Dispose();
            _playbackA = framesA;
        }

        if (!ReferenceEquals(_playbackB, framesB))
        {
            _playbackB?.Dispose();
            _playbackB = framesB;
        }

        _playbackWindowStart = windowStart;
        _takeLengthMs = length;
        _enhancePlaybackA = enhanceA;
        _enhancePlaybackB = enhanceB;
        UpdateTempoControls();
        RedrawTempoMarkers();
        return true;
    }

    private void SwingList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressSwingList || SwingList.SelectedItem is not SwingEntry entry)
        {
            return;
        }

        if (SwingCatalog.SameFolder(entry.FolderPath, _loadedFolder))
        {
            return;
        }

        if (_saving || _opening || _strikeActive)
        {
            ReselectLoadedSwing();
            return;
        }

        LoadSwing(entry.FolderPath);
    }

    private void LoadSwing(string folder)
    {
        _playing = false;
        StopPlaybackLoop();
        _playbackClock.Stop();
        _opening = true;
        StatusDetail.Text = "Opening swing…";
        Task.Run(() =>
        {
            try
            {
                var loaded = TakeReader.Read(folder);
                Dispatcher.BeginInvoke(() =>
                {
                    if (_closing)
                    {
                        loaded.Dispose();
                        _opening = false;
                        return;
                    }

                    if (!HoldFrames(loaded.CameraA, loaded.CameraB, 0, enhanceA: false, enhanceB: false))
                    {
                        Log.Warn($"Swing {folder} has no video.");
                        _opening = false;
                        StatusDetail.Text = "This swing has no video.";
                        RefreshSwingList();
                        return;
                    }

                    _loadedFolder = folder;
                    _lastTakeFolder = folder;
                    LoadDrawings();
                    LoadTempo(loaded.ContactMs);
                    _opening = false;
                    PauseAtStart();
                });
            }
            catch (Exception ex)
            {
                Log.Error($"Opening swing {folder} failed.", ex);
                Dispatcher.BeginInvoke(() =>
                {
                    _opening = false;
                    if (!_closing)
                    {
                        StatusDetail.Text = ex.Message;
                        RefreshSwingList();
                    }
                });
            }
        });
    }

    private void PauseAtStart()
    {
        _playing = false;
        _showingTake = true;
        StopPlaybackLoop();
        _playbackClock.Stop();
        _replayCount = NormalizedReplayCount();
        _replayIndex = 0;
        _playheadMs = 0;
        _previousPlayheadMs = 0;
        _shownA = -1;
        _shownB = -1;
        StatusDetail.Text = PausedStatus;
        ShowCurrentFrame();
        ShowPlaybackControls();
    }

    private void RefreshSwingList()
    {
        var entries = SwingCatalog.List(_settings.SessionFolder);
        _suppressSwingList = true;
        SwingList.ItemsSource = entries;
        SwingList.SelectedItem = entries.FirstOrDefault(entry => SwingCatalog.SameFolder(entry.FolderPath, _loadedFolder));
        _suppressSwingList = false;
    }

    private void ReselectLoadedSwing()
    {
        _suppressSwingList = true;
        if (SwingList.ItemsSource is IEnumerable<SwingEntry> entries)
        {
            SwingList.SelectedItem = entries.FirstOrDefault(entry => SwingCatalog.SameFolder(entry.FolderPath, _loadedFolder));
        }

        _suppressSwingList = false;
    }

    private void PlayPause_Click(object sender, RoutedEventArgs e)
    {
        if (!HasTake())
        {
            return;
        }

        if (_playing)
        {
            PausePlayback();
            return;
        }

        ExitDrawMode();
        var startFromBeginning = !_showingTake || _playheadMs >= _takeLengthMs - 20 || ShouldRestartFromBeginningOnPlay();
        ResumePlayback(fromStart: startFromBeginning);
    }

    private void BackFrame_Click(object sender, RoutedEventArgs e) => StepFrame(-1);

    private void ForwardFrame_Click(object sender, RoutedEventArgs e) => StepFrame(1);

    private void PlaybackSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_sliderInternal || _closing || !HasTake())
        {
            return;
        }

        _previousPlayheadMs = PlaybackSlider.Value;
        _playheadMs = PlaybackSlider.Value;
        if (!_playing)
        {
            if (!_showingTake)
            {
                _replayIndex = 0;
                _replayCount = NormalizedReplayCount();
            }

            _showingTake = true;
            StopPlaybackLoop();
            _playbackClock.Stop();
            StatusDetail.Text = PausedStatus;
        }

        ShowCurrentFrame();
        ShowPlaybackControls();
    }

    private void StepFrame(int direction)
    {
        if (!HasTake())
        {
            return;
        }

        var times = FrameTimes();
        if (times.Count == 0)
        {
            return;
        }

        var wasShowing = _showingTake;
        var current = DisplayedSessionTime();
        double target;
        if (!wasShowing)
        {
            target = direction < 0 ? times[^1] : times[0];
            _replayIndex = 0;
            _replayCount = NormalizedReplayCount();
        }
        else if (direction < 0)
        {
            target = times[0];
            for (var i = times.Count - 1; i >= 0; i--)
            {
                if (times[i] < current - 0.05)
                {
                    target = times[i];
                    break;
                }
            }
        }
        else
        {
            target = times[^1];
            foreach (var time in times)
            {
                if (time > current + 0.05)
                {
                    target = time;
                    break;
                }
            }
        }

        _playing = false;
        _showingTake = true;
        StopPlaybackLoop();
        _playbackClock.Stop();
        StatusDetail.Text = PausedStatus;
        _previousPlayheadMs = target;
        _playheadMs = target;
        ShowCurrentFrame();
        ShowPlaybackControls();
    }

    private void PausePlayback()
    {
        _playing = false;
        _showingTake = true;
        StopPlaybackLoop();
        _playbackClock.Stop();
        StatusDetail.Text = PausedStatus;
        ShowPlaybackControls();
    }

    private void ResumePlayback(bool fromStart)
    {
        _scrubbing = false;
        if (fromStart)
        {
            _replayCount = NormalizedReplayCount();
            _replayIndex = 0;
            _playheadMs = 0;
            _previousPlayheadMs = 0;
            _shownA = -1;
            _shownB = -1;
            _playbackClock.Restart();
        }
        else if (!_playbackClock.IsRunning)
        {
            _playbackClock.Start();
        }

        _playing = true;
        _showingTake = true;
        _saving = false;
        StatusDetail.Text = ReplayStatus();
        _playbackStamp = _playbackClock.Elapsed.TotalMilliseconds;
        SuspendTempoLoopForPlayback();
        ResetPlaybackTempoCues(fromStart);
        StartPlaybackLoop();
        ShowCurrentFrame(forceRedraw: true);
        ShowPlaybackControls();
    }

    private void StartPlaybackLoop()
    {
        if (!_playbackHooked)
        {
            _playbackHooked = true;
            CompositionTarget.Rendering += OnPlaybackRendering;
        }
    }

    private void StopPlaybackLoop()
    {
        if (_playbackHooked)
        {
            _playbackHooked = false;
            CompositionTarget.Rendering -= OnPlaybackRendering;
        }
    }

    private void OnPlaybackRendering(object? sender, EventArgs e) => AdvancePlayback();

    private void AdvancePlayback()
    {
        if (!_playing || _closing || _scrubbing)
        {
            if (_scrubbing)
            {
                _playbackStamp = _playbackClock.Elapsed.TotalMilliseconds;
            }

            return;
        }

        var elapsed = _playbackClock.Elapsed.TotalMilliseconds;
        var delta = Math.Max(0, elapsed - _playbackStamp);
        _playbackStamp = elapsed;
        _previousPlayheadMs = _playheadMs;
        _playheadMs += delta * PlaybackRate();
        CheckPlaybackTempoCues(_previousPlayheadMs, _playheadMs);
        if (_playheadMs > _takeLengthMs)
        {
            _replayIndex++;
            if (_replayIndex >= _replayCount)
            {
                EndPlayback();
                return;
            }

            _playheadMs = 0;
            _previousPlayheadMs = 0;
            _shownA = -1;
            _shownB = -1;
            StatusDetail.Text = ReplayStatus();
            ResetPlaybackTempoCues(fromStart: true);
        }

        ShowCurrentFrame();
        ShowPlaybackControls();
    }

    private void ShowCurrentFrame(bool forceRedraw = false)
    {
        var changedA = ShowPlaybackPane(_playbackA, CameraAImage, ref _shownA, _enhancePlaybackA);
        var changedB = ShowPlaybackPane(_playbackB, CameraBImage, ref _shownB, _enhancePlaybackB);
        if (forceRedraw || changedA || changedB)
        {
            RedrawDrawings();
        }
    }

    private bool ShowPlaybackPane(FrameSlice? slice, Image image, ref int shownIndex, bool enhance)
    {
        if (slice is null || slice.Frames.Count == 0)
        {
            return false;
        }

        var index = FrameAt(slice, _playheadMs, _playbackWindowStart);
        if (index != shownIndex)
        {
            shownIndex = index;
            image.Source = CameraPreview.CopyFrame(slice.Frames[index].Frame, enhance);
            return true;
        }

        return false;
    }

    private void EndPlayback(bool resumeTempoLoop = true)
    {
        _playing = false;
        _showingTake = false;
        _scrubbing = false;
        StopPlaybackLoop();
        _playbackClock.Stop();
        _playheadMs = 0;
        _previousPlayheadMs = 0;
        _shownA = -1;
        _shownB = -1;
        ExitDrawMode();
        RedrawDrawings();
        _saving = false;
        if (!_closing && (StatusDetail.Text.StartsWith("Replay ", StringComparison.Ordinal) || StatusDetail.Text == PausedStatus))
        {
            StatusDetail.Text = _launchMonitorStatus ?? "";
        }

        ShowPlaybackControls();
        if (resumeTempoLoop)
        {
            ResumeTempoLoopIfEnabled();
        }
    }

    private bool HasTake() => _takeLengthMs > 0 && (_playbackA is { Frames.Count: > 0 } || _playbackB is { Frames.Count: > 0 });

    private List<double> FrameTimes()
    {
        var times = new List<double>();
        AddFrameTimes(_playbackA, times);
        AddFrameTimes(_playbackB, times);
        times.Sort();
        var unique = new List<double>();
        foreach (var time in times)
        {
            if (unique.Count == 0 || time - unique[^1] > 0.05)
            {
                unique.Add(time);
            }
        }

        return unique;
    }

    private void AddFrameTimes(FrameSlice? slice, List<double> times)
    {
        if (slice is null)
        {
            return;
        }

        foreach (var frame in slice.Frames)
        {
            times.Add(frame.TimeMs - _playbackWindowStart);
        }
    }

    private double DisplayedSessionTime()
    {
        double? time = null;
        if (_playbackA is { Frames.Count: > 0 })
        {
            time = _playbackA.Frames[FrameAt(_playbackA, _playheadMs, _playbackWindowStart)].TimeMs - _playbackWindowStart;
        }

        if (_playbackB is { Frames.Count: > 0 })
        {
            var other = _playbackB.Frames[FrameAt(_playbackB, _playheadMs, _playbackWindowStart)].TimeMs - _playbackWindowStart;
            time = time is null ? other : Math.Max(time.Value, other);
        }

        return time ?? _playheadMs;
    }

    private void ShowPlaybackControls()
    {
        if (_closing)
        {
            return;
        }

        var hasTake = HasTake();
        BackFrameButton.IsEnabled = hasTake;
        ForwardFrameButton.IsEnabled = hasTake;
        PlayPauseButton.IsEnabled = hasTake;
        PlaybackSlider.IsEnabled = hasTake;
        UpdateDrawButtons();
        PlayPauseIcon.Text = _playing ? "\uE103" : "\uE102";
        var playLabel = _playing ? "Pause" : "Play";
        PlayPauseButton.ToolTip = playLabel;
        System.Windows.Automation.AutomationProperties.SetName(PlayPauseButton, playLabel);
        if (!hasTake)
        {
            return;
        }

        _sliderInternal = true;
        PlaybackSlider.Maximum = Math.Max(_takeLengthMs, 1);
        if (!_scrubbing)
        {
            PlaybackSlider.Value = Math.Clamp(_playheadMs, 0, PlaybackSlider.Maximum);
        }

        _sliderInternal = false;
    }

    private string ReplayStatus() => $"Replay {_replayIndex + 1} of {_replayCount}";

    private double PlaybackRate()
    {
        return _settings.PlaybackSpeed switch
        {
            "1/4" => 0.25,
            "1/3" => 1d / 3d,
            "1/2" => 0.5,
            _ => 1
        };
    }

    private static int FrameAt(FrameSlice slice, double playheadMs, double windowStart)
    {
        var index = 0;
        for (var i = 0; i < slice.Frames.Count; i++)
        {
            if (slice.Frames[i].TimeMs - windowStart <= playheadMs)
            {
                index = i;
            }
            else
            {
                break;
            }
        }

        return index;
    }

    private static double TakeLength(FrameSlice framesA, FrameSlice framesB, double windowStart)
    {
        var length = 0d;
        if (framesA.Frames.Count > 0)
        {
            length = Math.Max(length, framesA.Frames[^1].TimeMs - windowStart);
        }

        if (framesB.Frames.Count > 0)
        {
            length = Math.Max(length, framesB.Frames[^1].TimeMs - windowStart);
        }

        return length;
    }

    private static string ProductVersion()
    {
        var version = Assembly.GetExecutingAssembly().GetName().Version;
        return version is null ? "" : $"{version.Major}.{version.Minor}.{version.Build}";
    }

    private static bool IsBufferStatus(string text) => text.StartsWith("Buffer ", StringComparison.Ordinal);

    private static bool IsLaunchMonitorStatus(string text) =>
        text is WatchingLaunchMonitorStatus or NpcapMissingStatus or LaunchMonitorAdapterStatus or LaunchMonitorOpenStatus;

    private static bool IsBusyStatus(string text) =>
        text is StrikeStatus or PausedStatus
        || text.StartsWith("Replay ", StringComparison.Ordinal)
        || text.StartsWith("Saving ", StringComparison.Ordinal)
        || text.StartsWith("Restarting ", StringComparison.Ordinal);

    private static string StatusFor(LaunchMonitorWatchState state) => state switch
    {
        LaunchMonitorWatchState.Watching => WatchingLaunchMonitorStatus,
        LaunchMonitorWatchState.NpcapMissing => NpcapMissingStatus,
        LaunchMonitorWatchState.AdapterNotFound => LaunchMonitorAdapterStatus,
        _ => LaunchMonitorOpenStatus
    };

    private void ShowLaunchMonitorIdle()
    {
        if (_launchMonitorStatus == WatchingLaunchMonitorStatus
            && (StatusDetail.Text.Length == 0 || IsBufferStatus(StatusDetail.Text)))
        {
            StatusDetail.Text = WatchingLaunchMonitorStatus;
        }
    }

    private void SetMicrophoneStatus(string? message)
    {
        if (IsLaunchMonitor)
        {
            return;
        }

        if (message is not null)
        {
            StatusDetail.Text = message;
            return;
        }

        if (StatusDetail.Text is ChooseMicrophoneStatus or MicrophoneUnavailableStatus)
        {
            StatusDetail.Text = "";
        }
    }

    private void MicrophoneList_PreviewMouseLeftButtonDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (MicrophoneList.IsDropDownOpen)
        {
            return;
        }

        ShowMicrophone();
    }

    private sealed record MicrophoneChoice(string? Id, string Name, string? StoredName)
    {
        public override string ToString() => Name;
    }

    private void PlayBrandSwoop()
    {
        if (BrandSwoopDraw.Data is not Geometry geometry)
        {
            return;
        }

        var length = 0.0;
        var flattened = geometry.GetFlattenedPathGeometry();
        static double Distance(System.Windows.Point start, System.Windows.Point end)
        {
            var dx = end.X - start.X;
            var dy = end.Y - start.Y;
            return Math.Sqrt((dx * dx) + (dy * dy));
        }
        foreach (var figure in flattened.Figures)
        {
            var point = figure.StartPoint;
            foreach (var segment in figure.Segments)
            {
                if (segment is LineSegment line)
                {
                    length += Distance(point, line.Point);
                    point = line.Point;
                }
                else if (segment is PolyLineSegment poly)
                {
                    foreach (var next in poly.Points)
                    {
                        length += Distance(point, next);
                        point = next;
                    }
                }
            }
        }

        if (length < 1 || BrandSwoopDraw.StrokeThickness < 1)
        {
            return;
        }

        var units = length / BrandSwoopDraw.StrokeThickness;
        BrandSwoopDraw.StrokeDashArray = new DoubleCollection { units, units };
        BrandSwoopDraw.BeginAnimation(
            System.Windows.Shapes.Path.StrokeDashOffsetProperty,
            new DoubleAnimation(units, 0, TimeSpan.FromMilliseconds(1100))
            {
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseInOut }
            });
    }

    private void ShowTransport()
    {
        _settings.PlaybackSpeed = NormalizedPlaybackSpeed();
        _settings.ReplaysBeforeLive = NormalizedReplayCount();
        PlaybackSpeedValue.Text = _settings.PlaybackSpeed;
        ReplayValue.Text = $"{_settings.ReplaysBeforeLive}x";
    }

    private string NormalizedPlaybackSpeed()
    {
        return Array.IndexOf(PlaybackSpeeds, _settings.PlaybackSpeed) >= 0 ? _settings.PlaybackSpeed : "1/1";
    }

    private int NormalizedReplayCount()
    {
        return Math.Clamp(_settings.ReplaysBeforeLive, 1, 3);
    }

    private int NormalizedSwingsToKeep()
    {
        return Math.Clamp(_settings.SwingsToKeep <= 0 ? 10 : _settings.SwingsToKeep, 1, 50);
    }

    private void Settings_Click(object sender, RoutedEventArgs e)
    {
        var oldPathA = _settings.CameraADevicePath;
        var oldPathB = _settings.CameraBDevicePath;
        var width = _settings.CaptureWidth;
        var height = _settings.CaptureHeight;
        var framesPerSecond = _settings.CaptureFramesPerSecond;
        var fourCc = _settings.CaptureFourCc;
        var microphone = string.IsNullOrEmpty(_levelMeter.DeviceId) ? null : (MicrophoneList.SelectedItem as MicrophoneChoice)?.Name;
        var calibration = new CalibrationHost(
            microphone,
            _levelMeter.DeviceId,
            tap => _audioTap = tap,
            on => _calibrating = on);
        var dialog = new SettingsWindow(_settings, calibration) { Owner = this };
        if (dialog.ShowDialog() != true)
        {
            return;
        }

        SettingsStore.Save(_settings);
        Log.Info($"Settings changed: session folder {_settings.SessionFolder}, keep {NormalizedSwingsToKeep()} unsaved, capture {_settings.CaptureWidth}x{_settings.CaptureHeight} {_settings.CaptureFramesPerSecond:0.##} fps {_settings.CaptureFourCc}, trigger {TriggerSources.Normalize(_settings.TriggerSource)}, threshold {_settings.TriggerThreshold}, window {_settings.SecondsBeforeImpact:0.0} s before / {_settings.SecondsAfterImpact:0.0} s after.");
        ApplyTriggerSource();
        SwingCatalog.Trim(_settings.SessionFolder, NormalizedSwingsToKeep(), _loadedFolder);
        RefreshSwingList();

        var cameraAChanged = !string.Equals(oldPathA, _settings.CameraADevicePath, StringComparison.OrdinalIgnoreCase);
        var cameraBChanged = !string.Equals(oldPathB, _settings.CameraBDevicePath, StringComparison.OrdinalIgnoreCase);
        var modeChanged = width != _settings.CaptureWidth
            || height != _settings.CaptureHeight
            || Math.Abs(framesPerSecond - _settings.CaptureFramesPerSecond) > 0.1
            || !string.Equals(fourCc, _settings.CaptureFourCc, StringComparison.OrdinalIgnoreCase);

        if (cameraAChanged || cameraBChanged || modeChanged)
        {
            // Stop affected cameras first so swapping A <-> B releases DirectShow handles before reopening.
            if (cameraAChanged || modeChanged)
            {
                _previewA.Stop();
            }

            if (cameraBChanged || modeChanged)
            {
                _previewB.Stop();
            }

            RefreshCameras();
            if (cameraAChanged || modeChanged)
            {
                ApplyPane(true);
            }

            if (cameraBChanged || modeChanged)
            {
                ApplyPane(false);
            }
        }
    }

    private void CameraAList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        AssignFromList(true, CameraAList, CameraAMessage);
    }

    private void CameraBList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        AssignFromList(false, CameraBList, CameraBMessage);
    }

    private void CameraList_PreviewMouseLeftButtonDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (sender is ComboBox { IsDropDownOpen: false })
        {
            RefreshCameras();
        }
    }

    private void AssignFromList(bool isA, ComboBox list, TextBlock message)
    {
        if (_suppressSelection)
        {
            return;
        }

        var camera = list.SelectedItem as CameraDevice;
        if (camera is null)
        {
            return;
        }

        var otherPath = isA ? _settings.CameraBDevicePath : _settings.CameraADevicePath;
        var ownPath = isA ? _settings.CameraADevicePath : _settings.CameraBDevicePath;
        if (!string.IsNullOrEmpty(otherPath) && string.Equals(camera.DevicePath, otherPath, StringComparison.OrdinalIgnoreCase))
        {
            message.Text = "That camera is already used in the other pane.";
            Select(list, _cameras.FirstOrDefault(item => string.Equals(item.DevicePath, ownPath, StringComparison.OrdinalIgnoreCase)));
            return;
        }

        if (isA)
        {
            _settings.CameraADevicePath = camera.DevicePath;
            _settings.CameraAFriendlyName = camera.Name;
        }
        else
        {
            _settings.CameraBDevicePath = camera.DevicePath;
            _settings.CameraBFriendlyName = camera.Name;
        }

        SettingsStore.Save(_settings);
        ApplyPane(isA);
    }

    private void RefreshCameras()
    {
        _cameras = CameraEnumerator.List();
        AdoptMovedCamera(true);
        AdoptMovedCamera(false);
        DeduplicateCameraAssignments();
        _suppressSelection = true;
        CameraAList.ItemsSource = _cameras;
        CameraBList.ItemsSource = _cameras;
        CameraAList.SelectedItem = _cameras.FirstOrDefault(camera => string.Equals(camera.DevicePath, _settings.CameraADevicePath, StringComparison.OrdinalIgnoreCase));
        CameraBList.SelectedItem = _cameras.FirstOrDefault(camera => string.Equals(camera.DevicePath, _settings.CameraBDevicePath, StringComparison.OrdinalIgnoreCase));
        _suppressSelection = false;
    }

    private void DeduplicateCameraAssignments()
    {
        if (string.IsNullOrEmpty(_settings.CameraADevicePath)
            || !string.Equals(_settings.CameraADevicePath, _settings.CameraBDevicePath, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var spare = _cameras.FirstOrDefault(camera =>
            !string.Equals(camera.DevicePath, _settings.CameraADevicePath, StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrEmpty(_settings.CameraBFriendlyName)
            && string.Equals(camera.Name, _settings.CameraBFriendlyName, StringComparison.OrdinalIgnoreCase));

        if (spare is not null)
        {
            _settings.CameraBDevicePath = spare.DevicePath;
            _settings.CameraBFriendlyName = spare.Name;
            Log.Warn($"Camera A and Camera B pointed to the same device; reassigned Camera B to {spare.Label} ({spare.DevicePath}).");
        }
        else
        {
            _settings.CameraBDevicePath = null;
            _settings.CameraBFriendlyName = null;
            Log.Warn("Camera A and Camera B pointed to the same device; cleared Camera B so it can be reassigned.");
        }

        SettingsStore.Save(_settings);
    }

    private void AdoptMovedCamera(bool isA)
    {
        var path = isA ? _settings.CameraADevicePath : _settings.CameraBDevicePath;
        var name = isA ? _settings.CameraAFriendlyName : _settings.CameraBFriendlyName;
        var otherPath = isA ? _settings.CameraBDevicePath : _settings.CameraADevicePath;
        var moved = FindMovedCamera(_cameras, path, name, otherPath);
        if (moved is null || path is null)
        {
            return;
        }

        if (isA)
        {
            _settings.CameraADevicePath = moved.DevicePath;
        }
        else
        {
            _settings.CameraBDevicePath = moved.DevicePath;
        }

        if (_settings.CameraControls.Remove(path, out var controls))
        {
            _settings.CameraControls[moved.DevicePath] = controls;
        }

        SettingsStore.Save(_settings);
        Log.Info($"{(isA ? "Camera A" : "Camera B")} moved from {path} to {moved.DevicePath}; kept its {controls?.Count ?? 0} saved control value(s).");
    }

    /// <summary>The camera that a saved path now belongs to after Windows gave it a new USB path, if exactly one camera can match.</summary>
    private static CameraDevice? FindMovedCamera(IReadOnlyList<CameraDevice> cameras, string? path, string? name, string? otherPath)
    {
        if (string.IsNullOrEmpty(path) || string.IsNullOrEmpty(name)
            || cameras.Any(camera => string.Equals(camera.DevicePath, path, StringComparison.OrdinalIgnoreCase)))
        {
            return null;
        }

        var matches = cameras
            .Where(camera => camera.Name == name && !string.Equals(camera.DevicePath, otherPath, StringComparison.OrdinalIgnoreCase))
            .ToList();
        return matches.Count == 1 ? matches[0] : null;
    }

    private void ApplyPane(bool isA)
    {
        var preview = isA ? _previewA : _previewB;
        var image = isA ? CameraAImage : CameraBImage;
        var picker = isA ? CameraAPicker : CameraBPicker;
        var message = isA ? CameraAMessage : CameraBMessage;
        var stats = isA ? CameraAStats : CameraBStats;
        var path = isA ? _settings.CameraADevicePath : _settings.CameraBDevicePath;

        var gear = isA ? CameraASettings : CameraBSettings;
        var tools = isA ? CameraATools : CameraBTools;
        var ring = isA ? _framesA : _framesB;
        preview.BeginStop();
        ring.Clear();
        image.Source = null;
        stats.Text = "";
        gear.IsEnabled = false;
        tools.Visibility = Visibility.Collapsed;
        if (isA)
        {
            _previewAFailed = false;
        }
        else
        {
            _previewBFailed = false;
        }

        if (string.IsNullOrEmpty(path))
        {
            LeaveDrawMode(isA);
            picker.Visibility = Visibility.Visible;
            message.Text = _cameras.Count == 0 ? "No cameras found." : "";
            return;
        }

        AdoptMovedCamera(isA);
        DeduplicateCameraAssignments();
        path = (isA ? _settings.CameraADevicePath : _settings.CameraBDevicePath);
        if (string.IsNullOrEmpty(path))
        {
            LeaveDrawMode(isA);
            picker.Visibility = Visibility.Visible;
            message.Text = _cameras.Count == 0 ? "No cameras found." : "";
            return;
        }

        var label = isA ? "Camera A" : "Camera B";
        var camera = _cameras.FirstOrDefault(item => string.Equals(item.DevicePath, path, StringComparison.OrdinalIgnoreCase));
        if (camera is null)
        {
            Log.Warn($"{label} saved camera was not found ({(isA ? _settings.CameraAFriendlyName : _settings.CameraBFriendlyName)}, {path}). {_cameras.Count} camera(s) connected: {string.Join(", ", _cameras.Select(item => item.Name))}.");
            LeaveDrawMode(isA);
            picker.Visibility = Visibility.Visible;
            message.Text = "Saved camera was not found.";
            if (isA)
            {
                _previewAFailed = true;
            }
            else
            {
                _previewBFailed = true;
            }

            return;
        }

        picker.Visibility = Visibility.Collapsed;
        message.Text = "";
        stats.Text = "Opening…";
        gear.IsEnabled = true;
        tools.Visibility = Visibility.Visible;
        if (!BaslerCameras.IsBaslerPath(path))
        {
            try
            {
                CameraModeLister.Remember(path, CameraModeLister.List(path));
            }
            catch (Exception ex)
            {
                Log.Warn($"{label} did not list its capture modes.", ex);
                CameraModeLister.Remember(path, []);
            }
        }

        VisualImpactDetector.ResetSyncEstimate();
        _settings.CameraControls.TryGetValue(path, out var controls);
        if (BaslerCameras.IsBaslerPath(path))
        {
            Log.Info($"{label} opening {camera.Name} (serial {BaslerCameras.SerialFromPath(path)}), {controls?.Count ?? 0} saved control value(s).");
        }
        else
        {
            Log.Info($"{label} opening {camera.Name} (DirectShow index {camera.Index}), requesting {_settings.CaptureWidth}x{_settings.CaptureHeight} {_settings.CaptureFramesPerSecond:0.##} fps {_settings.CaptureFourCc}, {controls?.Count ?? 0} saved control value(s).");
        }

        preview.Start(camera.Index, _settings.CaptureWidth, _settings.CaptureHeight, _settings.CaptureFramesPerSecond, _settings.CaptureFourCc, path, controls, frame =>
        {
            ring.Add(_clock.ElapsedMilliseconds, frame, RetentionSeconds());
        });
    }

    private void LeaveDrawMode(bool isA)
    {
        if (_drawTool is not null && _drawOnA == isA)
        {
            ExitDrawMode();
        }
    }

    private void CameraASettings_Click(object sender, RoutedEventArgs e) => OpenCameraSettings(true);

    private void CameraBSettings_Click(object sender, RoutedEventArgs e) => OpenCameraSettings(false);

    private void OpenCameraSettings(bool isA)
    {
        var path = isA ? _settings.CameraADevicePath : _settings.CameraBDevicePath;
        var preview = isA ? _previewA : _previewB;
        if (string.IsNullOrEmpty(path))
        {
            return;
        }

        if (BaslerCameras.IsBaslerPath(path))
        {
            _ = OpenBaslerSettingsAsync(isA, path, preview);
            return;
        }

        var opened = preview.RequestSettings(values =>
        {
            _settings.CameraControls[path] = new Dictionary<string, double>(values);
            SettingsStore.Save(_settings);
            Log.Info($"{(isA ? "Camera A" : "Camera B")} settings dialog closed; saved {string.Join(", ", values.OrderBy(pair => pair.Key).Select(pair => $"{pair.Key}={pair.Value:0.##}"))}.");
            StatusDetail.Text = "Camera settings saved.";
        });
        if (!opened)
        {
            StatusDetail.Text = "The camera is not open.";
        }
    }

    private async Task OpenBaslerSettingsAsync(bool isA, string path, CameraPreview preview)
    {
        var label = isA ? "Camera A" : "Camera B";
        try
        {
            BaslerCameraSettingsSnapshot snapshot;
            try
            {
                snapshot = await preview.RequestBaslerSettingsAsync();
            }
            catch (Exception ex)
            {
                Log.Warn($"{label} Basler settings could not be read: {ex.Message}");
                StatusDetail.Text = "The Basler camera is not open yet.";
                return;
            }

            var friendly = isA ? _settings.CameraAFriendlyName : _settings.CameraBFriendlyName;
            var title = string.IsNullOrWhiteSpace(friendly) ? $"{label} (Basler)" : $"{label} — {friendly}";
            var dialog = new BaslerSettingsWindow(title, snapshot, patch => preview.RequestBaslerSettingsAsync(patch)) { Owner = this };
            if (dialog.ShowDialog() == true && dialog.SavedPatch is { } saved)
            {
                var values = BaslerCameras.ToControlDictionary(saved);
                _settings.CameraControls[path] = values;
                SettingsStore.Save(_settings);
                var binLabel = saved.Binning > 1 ? $"{saved.Binning}x{saved.Binning} {(saved.BinningSum ? "Sum" : "Avg")}" : "1x1";
                Log.Info($"{label} Basler settings saved: {saved.Width}x{saved.Height} (bin {binLabel}, offset {saved.OffsetX},{saved.OffsetY}), exposure {saved.ExposureUs:0} us, gain {saved.GainDb:0.0} dB, gamma {saved.Gamma:0.00}, flip=({saved.ReverseX},{saved.ReverseY}).");
                StatusDetail.Text = "Basler camera settings saved.";
            }
        }
        catch (Exception ex)
        {
            Log.Error($"{label} Basler settings dialog failed.", ex);
            StatusDetail.Text = $"Could not open Basler settings: {ex.Message}";
        }
    }

    private void ShowFrameA(BitmapSource bitmap, int width, int height, double framesPerSecond) =>
        ShowFrame(CameraAImage, CameraAStats, CameraAPicker, bitmap, width, height, framesPerSecond);

    private void ShowFrameB(BitmapSource bitmap, int width, int height, double framesPerSecond) =>
        ShowFrame(CameraBImage, CameraBStats, CameraBPicker, bitmap, width, height, framesPerSecond);

    private void ShowFrame(Image image, TextBlock stats, StackPanel picker, BitmapSource bitmap, int width, int height, double framesPerSecond)
    {
        if (_closing || (_showingTake && IsPlaybackImage(image)))
        {
            return;
        }

        image.Source = bitmap;
        picker.Visibility = Visibility.Collapsed;
        if (framesPerSecond >= 10)
        {
            _restartAttempts = 0;
            _inUseDialogShown = false;
            if (StatusDetail.Text is "The cameras stayed at a low frame rate." or "Restarting cameras…" or "Reopening Camera A…" or "Reopening Camera B…")
            {
                StatusDetail.Text = "";
            }
        }
        stats.Text = framesPerSecond > 0
            ? $"{width}×{height}   {framesPerSecond:0} fps"
            : $"{width}×{height}";
    }

    private bool IsPlaybackImage(Image image)
    {
        if (image == CameraAImage)
        {
            return _playbackA is { Frames.Count: > 0 };
        }

        if (image == CameraBImage)
        {
            return _playbackB is { Frames.Count: > 0 };
        }

        return false;
    }

    private void ShowPreviewError(bool isA, string message)
    {
        if (_closing)
        {
            return;
        }

        var picker = isA ? CameraAPicker : CameraBPicker;
        var error = isA ? CameraAMessage : CameraBMessage;
        var stats = isA ? CameraAStats : CameraBStats;
        if (isA)
        {
            _previewAFailed = true;
        }
        else
        {
            _previewBFailed = true;
        }
        picker.Visibility = Visibility.Visible;
        error.Text = message;
        stats.Text = "";
    }

    private void Select(ComboBox list, CameraDevice? camera)
    {
        _suppressSelection = true;
        list.SelectedItem = camera;
        _suppressSelection = false;
    }

    private static bool IsOnScreen(double left, double top, double width, double height)
    {
        var screenLeft = SystemParameters.VirtualScreenLeft;
        var screenTop = SystemParameters.VirtualScreenTop;
        var screenRight = screenLeft + SystemParameters.VirtualScreenWidth;
        var screenBottom = screenTop + SystemParameters.VirtualScreenHeight;
        return left + width > screenLeft + 80
            && top + height > screenTop + 80
            && left < screenRight - 80
            && top < screenBottom - 80;
    }

    private sealed class PendingTake
    {
        public required int Sequence { get; init; }

        public bool ContactResolved { get; set; }

        public required SwingSession Session { get; init; }

        public required FrameSlice FramesA { get; init; }

        public required FrameSlice FramesB { get; init; }

        public required AudioSlice Audio { get; init; }

        public required double WindowStart { get; init; }

        public required double TriggerMs { get; init; }

        public required int TriggerThreshold { get; init; }

        public required int Keep { get; init; }

        public required string SessionRoot { get; init; }

        public void DisposeFrames()
        {
            FramesA.Dispose();
            FramesB.Dispose();
        }
    }
}
