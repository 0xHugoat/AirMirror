using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Threading.Tasks;
using System.Windows.Threading;
using AirMirror.Services;

namespace AirMirror;

public partial class MainWindow : Window
{
    private readonly AppSettings _settings;
    private readonly AudioOutput _audio = new();
    private readonly AirPlayEngine _engine;
    private readonly DispatcherTimer _timer;
    private const int MaxLogLines = 200;
    private readonly Queue<string> _pendingLog = new();
    private readonly List<string> _logLines = new();

    private const int MaxPortraitFixes = 12;

    private IntPtr _mirrorHwnd = IntPtr.Zero;

    /// <summary>Video aspect (width / height) of the connected device: iPhone 9:19.5, iPad 3:4.</summary>
    private double _mirrorAspect = MirrorWindow.DefaultAspect;
    private string? _enginePath;
    private int _tick;
    private int _portraitFixes;
    private bool _ready;
    private bool _syncingVolume;
    private bool _started;
    private bool _measuring;
    private bool _restarting;
    private bool _autoMeasurePending;
    private NetworkSample? _lastSample;

    // mDNS state of the running engine: without UDP 5353 the PC is simply invisible to the
    // iPhone while the engine looks perfectly healthy. Checked every 10 s.
    private bool? _mdnsBound;
    private int _mdnsPid;
    private string _mdnsOwners = "";
    private readonly bool _packaged = AppPackage.IsPackaged;

    public MainWindow()
    {
        _settings = AppSettings.Load();
        InitializeComponent();

        _engine = new AirPlayEngine(_settings);
        _engine.LogReceived += AppendLog;
        _engine.Changed += () => Dispatcher.BeginInvoke(new Action(RefreshState));
        _engine.SourceGeometry += (width, height) =>
            Dispatcher.BeginInvoke(new Action(() => OnSourceGeometry(width, height)));

        NameBox.Text = _settings.DeviceName;
        FitCheck.IsChecked = _settings.FitIPhoneWindow;
        TopMostCheck.IsChecked = _settings.KeepMirrorOnTop;
        LowLatencyCheck.IsChecked = _settings.LowLatency;

        QualityBox.ItemsSource = Array.ConvertAll(QualityProfile.All, p => p.Label);
        QualityBox.SelectedIndex = Array.FindIndex(QualityProfile.All, p =>
            p.Id == (_settings.Quality.Length == 0 ? "fluid" : _settings.Quality));
        UpdateQualityNote();

        // On a short screen (or with high display scaling) the window would
        // overflow: clamp it to the work area.
        var workArea = SystemParameters.WorkArea;
        var maxHeight = Math.Max(560, workArea.Height - 24);
        if (Height > maxHeight)
        {
            Height = maxHeight;
        }

        SyncVolumeFromSystem();
        _ready = true;

        AppendLog($"AirMirror ready. Default audio device: {(_audio.IsAvailable ? "found" : "missing")}.");

        if (_packaged)
        {
            // The MSIX package declares the inbound rules: no button, no UAC (a packaged
            // process cannot elevate anyway).
            FirewallButton.Visibility = Visibility.Collapsed;
            AppendLog("Running as an MSIX package: firewall rules provided by the package.");
        }

        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _timer.Tick += (_, _) => RefreshState();
        _timer.Start();

        // The receiver starts by itself: the PC is visible as soon as the app opens.
        // In automatic mode, the Wi-Fi is measured before choosing the profile.
        Loaded += async (_, _) => await StartReceiverAsync();

        RefreshState();
    }

    private async Task StartReceiverAsync()
    {
        if (_started)
        {
            return;
        }

        _started = true;
        _enginePath = EngineLocator.Find(_settings.EnginePath);
        if (_enginePath is null)
        {
            RefreshState();
            return;
        }

        // The receiver starts before the measurement: UxPlay cannot change -s/-fps at
        // runtime, so measuring first only delayed discovery by the length of the probe
        // (~7 s) without changing the profile of the session being started.
        _engine.Start();
        RefreshState();

        if (_settings.Quality == "auto")
        {
            await RefreshAutoProfileAsync(log: true);
        }
    }

    // ======================= State =======================

    private void RefreshState()
    {
        _tick++;

        // The engine lookup no longer runs on every tick (it walks the PATH).
        if (_enginePath is null && _tick % 8 == 0)
        {
            _enginePath = EngineLocator.Find(_settings.EnginePath);
        }

        var warning = _enginePath is null ? Visibility.Visible : Visibility.Collapsed;
        if (EngineWarning.Visibility != warning)
        {
            EngineWarning.Visibility = warning;
        }

        var pid = _engine.ProcessId;
        if (pid is int processId)
        {
            if (_mdnsPid != processId)
            {
                // New engine process: its mDNS state is unknown until it had time to bind.
                _mdnsPid = processId;
                _mdnsBound = null;
            }

            if (_tick % 20 == 0)
            {
                UpdateMdnsState(processId);
            }

            // A closed mirror window is detected with a single IsWindow call, so the
            // expensive scan below is not needed to notice it.
            if (_mirrorHwnd != IntPtr.Zero && !MirrorWindow.IsAlive(_mirrorHwnd))
            {
                _mirrorHwnd = IntPtr.Zero;
                _portraitFixes = 0;
                MirrorWindow.PruneClosedWindows();
            }

            // Finding the window enumerates every top-level window of the session: it is
            // now only done while no window is known, at most once per second (was: on
            // every 500 ms tick, forever).
            if (_mirrorHwnd == IntPtr.Zero && _tick % 2 == 0)
            {
                var hwnd = MirrorWindow.Find(processId);
                if (hwnd != IntPtr.Zero)
                {
                    _mirrorHwnd = hwnd;
                    _portraitFixes = 0;
                    MirrorWindow.SetTitle(hwnd, $"Mirror — {_engine.ServerName}");
                    MirrorWindow.SetTopMost(hwnd, _settings.KeepMirrorOnTop);
                    AppendLog("Client connected: mirror window found.");
                    _autoMeasurePending = _settings.Quality == "auto";
                }
            }

            EnforceWindowShape();
            _engine.SetClientConnected(_mirrorHwnd != IntPtr.Zero);
        }
        else if (_mirrorHwnd != IntPtr.Zero)
        {
            _mirrorHwnd = IntPtr.Zero;
            MirrorWindow.PruneClosedWindows();
        }

        UpdateControls();
        UpdateStatus();
        FlushLog();

        if (_tick % 4 == 0)
        {
            SyncVolumeIfChanged();
        }

        if (_autoMeasurePending && _mirrorHwnd != IntPtr.Zero)
        {
            _autoMeasurePending = false;
            _ = MeasureDuringSessionAsync();
        }
    }

    // ======================= Quality and latency =======================

    private void UpdateQualityNote()
    {
        QualityNote.Text = _settings.EffectiveProfile.Short;
    }

    private void Quality_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready || QualityBox.SelectedIndex < 0)
        {
            return;
        }

        var profile = QualityProfile.All[QualityBox.SelectedIndex];
        if (profile.Id == _settings.Quality || (profile.Id == "fluid" && _settings.Quality.Length == 0))
        {
            return;
        }

        _settings.Quality = profile.Id;
        _settings.Save();
        UpdateQualityNote();

        if (profile.Id == "auto")
        {
            _ = ApplyAutoQualityAsync();
            return;
        }

        ApplyQualityChange(profile.Short);
    }

    /// <summary>Automatic mode: measure the link, derive a profile and apply it.</summary>
    private async Task ApplyAutoQualityAsync()
    {
        var sample = await MeasureNetworkAsync();
        if (sample is null)
        {
            AppendLog("Automatic profile: network not measurable, keeping 1080p 60 fps.");
            ApplyQualityChange(_settings.EffectiveProfile.Short);
            return;
        }

        _settings.AutoProfile = QualityProfile.Recommend(sample);
        _settings.Save();
        UpdateQualityNote();
        AppendLog($"Automatic profile: {Describe(sample)} → {_settings.EffectiveProfile.Short}.");
        ApplyQualityChange(_settings.EffectiveProfile.Short);
    }

    private async Task MeasureDuringSessionAsync()
    {
        // Let the first frame and the video stream settle before testing.
        await Task.Delay(3000);
        if (_mirrorHwnd == IntPtr.Zero)
        {
            return;
        }

        if (await RefreshAutoProfileAsync(log: true))
        {
            AppendLog("New frame rate selected: it will be requested on the next mirroring session (\"Disconnect\" button).");
        }
    }

    /// <summary>Measures the network and stores the recommended profile. Returns true if it changed.</summary>
    private async Task<bool> RefreshAutoProfileAsync(bool log)
    {
        var sample = await MeasureNetworkAsync();
        if (sample is null)
        {
            return false;
        }

        var recommended = QualityProfile.Recommend(sample);
        var changed = recommended != _settings.AutoProfile;
        _settings.AutoProfile = recommended;
        _settings.Save();
        UpdateQualityNote();

        if (log)
        {
            AppendLog(changed
                ? $"Wi-Fi: {Describe(sample)} → profile {_settings.EffectiveProfile.Short} (on next connection)."
                : $"Wi-Fi: {Describe(sample)} → profile {_settings.EffectiveProfile.Short} confirmed.");
        }

        return changed;
    }

    /// <summary>
    /// Applies frame rate/resolution. UxPlay does not change them at runtime:
    /// the engine has to be restarted, which ends the current mirroring session.
    /// </summary>
    private void ApplyQualityChange(string label)
    {
        if (_engine.ProcessId is null)
        {
            AppendLog($"Video quality: {label} (when reception starts).");
            return;
        }

        if (_mirrorHwnd != IntPtr.Zero)
        {
            AppendLog($"Video quality: {label} — applied on the iPhone's next connection.");
            return;
        }

        _ = RunEngineActionAsync(() => _engine.Restart(),
            $"Video quality: {label} — engine restarted.");
    }

    private async Task<NetworkSample?> MeasureNetworkAsync()
    {
        if (_measuring)
        {
            return _lastSample;
        }

        _measuring = true;
        NetworkDetail.Text = "Measuring…";
        try
        {
            var sample = await QualityProbe.MeasureAsync(_settings.Port);
            _lastSample = sample;
            UpdateNetworkCard(sample);
            return sample;
        }
        catch (Exception ex)
        {
            AppendLog("Network measurement failed: " + ex.Message);
            UpdateNetworkCard(null);
            return null;
        }
        finally
        {
            _measuring = false;
        }
    }

    private void UpdateNetworkCard(NetworkSample? sample)
    {
        if (sample is null)
        {
            NetworkTitle.Text = "Network unavailable";
            NetworkDetail.Text = "No gateway or AirPlay session to measure.";
            return;
        }

        NetworkTitle.Text = sample.IsClient
            ? $"iPhone {sample.Peer}"
            : $"Router / gateway {sample.Peer}";

        if (sample.AvgMs <= 0)
        {
            NetworkDetail.Text =
                $"No response (loss {sample.LossPercent:0} %) • {LinkText(sample)}. " +
                "The iPhone may ignore pings: measuring towards the router is still reliable.";
            return;
        }

        var jitter = sample.JitterMs > 0 ? $"jitter {sample.JitterMs:0.0} ms" : "no jitter";
        var loss = sample.LossPercent > 0 ? $"{sample.LossPercent:0} % loss" : "no loss";
        NetworkDetail.Text =
            $"Latency {sample.AvgMs:0} ms (min {sample.MinMs:0}, max {sample.MaxMs:0}, {jitter}) • {loss} • {LinkText(sample)}";
    }

    private static string LinkText(NetworkSample sample) => sample.LinkMbps > 0
        ? $"{(sample.Wireless ? "Wi-Fi" : "link")} {sample.LinkMbps:0} Mbit/s"
        : "unknown rate";

    private static string Describe(NetworkSample sample) => sample.AvgMs > 0
        ? $"{sample.AvgMs:0} ms, jitter {sample.JitterMs:0.0} ms, loss {sample.LossPercent:0} %, {LinkText(sample)}"
        : $"no response, loss {sample.LossPercent:0} %, {LinkText(sample)}";

    private async void Measure_Click(object sender, RoutedEventArgs e)
    {
        MeasureButton.IsEnabled = false;
        try
        {
            var sample = await MeasureNetworkAsync();
            if (sample is null)
            {
                return;
            }

            var recommended = QualityProfile.Recommend(sample);
            _settings.AutoProfile = recommended;
            _settings.Save();
            UpdateQualityNote();

            AppendLog($"Measurement: {Describe(sample)} → recommended {QualityProfile.ById(recommended).Short}" +
                      (_settings.Quality == "auto" ? " (applied on next connection)." : "."));
        }
        finally
        {
            MeasureButton.IsEnabled = true;
        }
    }

    private void LowLatency_Changed(object sender, RoutedEventArgs e)
    {
        if (!_ready)
        {
            return;
        }

        _settings.LowLatency = LowLatencyCheck.IsChecked == true;
        _settings.Save();
        ApplyQualityChange(_settings.LowLatency ? "minimum latency" : "smoothness first");
    }

    /// <summary>
    /// Shape of the client's video, read from the engine log:
    /// "geometry is (w,h)=(1080,1920) (source)". It is the only reliable source — the
    /// mirror window is resized by us, so its own size says nothing about the device.
    /// </summary>
    private void OnSourceGeometry(int width, int height)
    {
        var aspect = width / (double)height;
        if (Math.Abs(aspect - _mirrorAspect) < 0.01)
        {
            return;
        }

        _mirrorAspect = aspect;
        _portraitFixes = 0;

        var shape = aspect < 0.8 ? "portrait" : aspect > 1.2 ? "landscape" : "square-ish";
        AppendLog($"Device shape: {width}x{height} ({aspect:0.###}:1, {shape}) — mirror window fitted.");

        if (_mirrorHwnd != IntPtr.Zero && _settings.FitIPhoneWindow &&
            !MirrorWindow.IsFullscreen(_mirrorHwnd) && !MirrorWindow.IsMaximized(_mirrorHwnd))
        {
            MirrorWindow.ApplyAspect(_mirrorHwnd, _mirrorAspect);
        }
    }

    /// <summary>
    /// Keeps the mirror window in the shape of the device. GStreamer resizes its window
    /// when the first frame arrives (and on every rotation): sizing it once at
    /// discovery time does not hold.
    /// </summary>
    private void EnforceWindowShape()
    {
        if (_mirrorHwnd == IntPtr.Zero || !_settings.FitIPhoneWindow)
        {
            return;
        }

        if (MirrorWindow.IsFullscreen(_mirrorHwnd))
        {
            return;
        }

        // Maximized by the user: a deliberate choice, do not restore the window shape.
        if (MirrorWindow.IsMaximized(_mirrorHwnd))
        {
            return;
        }

        // Stop fighting manual resizes after a few attempts, unless the window
        // becomes oversized again (rotation).
        if (_portraitFixes >= MaxPortraitFixes && !MirrorWindow.IsOversized(_mirrorHwnd))
        {
            return;
        }

        if (!MirrorWindow.IsAspectSized(_mirrorHwnd, _mirrorAspect, 14))
        {
            MirrorWindow.ApplyAspect(_mirrorHwnd, _mirrorAspect);
            _portraitFixes++;

            if (_portraitFixes <= 2)
            {
                var (width, height) = MirrorWindow.SizeOf(_mirrorHwnd);
                AppendLog($"Mirror window fitted ({width}x{height}).");
            }
        }
    }

    /// <summary>
    /// Follows the mDNS socket of the engine. UxPlay stays alive and reports nothing when it
    /// loses the race for UDP 5353 (Bonjour, Chrome, other apps): the iPhone then never lists
    /// the PC. This is the only place where that failure becomes visible.
    /// </summary>
    private void UpdateMdnsState(int processId)
    {
        var bound = PortCheck.MdnsBound(processId);
        var owners = bound ? "" : PortCheck.MdnsOwners(processId);

        if (bound != _mdnsBound)
        {
            _mdnsBound = bound;
            AppendLog(bound
                ? "mDNS (UDP 5353) bound by the engine: the PC is discoverable."
                : $"mDNS (UDP 5353) taken by {(owners.Length > 0 ? owners : "another app")}: " +
                  "the PC will not appear in Screen Mirroring.");
        }

        _mdnsOwners = owners;
    }

    private void UpdateControls()
    {
        var running = _engine.ProcessId is not null;
        var connected = _mirrorHwnd != IntPtr.Zero;

        StartButton.IsEnabled = !_restarting;

        var startText = running ? "Stop receiving" : "Start receiving";
        if (!Equals(StartButton.Content, startText))
        {
            StartButton.Content = startText;
        }

        DisconnectButton.IsEnabled = running;
        FullscreenButton.IsEnabled = connected;
        CaptureButton.IsEnabled = connected;
        FirewallButton.IsEnabled = !_packaged && _enginePath is not null;
    }

    private void UpdateStatus()
    {
        var running = _engine.ProcessId is not null;
        var connected = _mirrorHwnd != IntPtr.Zero;

        if (_enginePath is null)
        {
            SetStatus("Engine not found", "MutedBrush",
                "Install the AirPlay engine (uxplay.exe) to enable reception.");
        }
        else if (!running)
        {
            SetStatus("Receiver stopped", "MutedBrush",
                "Start receiving: this PC will appear in \"Screen Mirroring\" on the iPhone or iPad.");
        }
        else if (!connected && _mdnsBound == false)
        {
            SetStatus("Invisible — mDNS port taken", "WarnBrush",
                $"UDP 5353 is held by {(_mdnsOwners.Length > 0 ? _mdnsOwners : "another app")}. " +
                "Without mDNS the PC never appears in Screen Mirroring: close that app, then restart reception.");
        }
        else if (!connected)
        {
            SetStatus("Ready — waiting for the device", "AccentBrush",
                $"Device: \"{_engine.ServerName}\" • ports {_settings.Port}-{_settings.Port + 2} • same Wi-Fi required.");
        }
        else
        {
            SetStatus("Device connected", "OkBrush",
                "Mirror shown in its window. Use \"Full screen\" or \"Screenshot\" to capture it.");
        }
    }

    private void SetStatus(string title, string brushKey, string detail)
    {
        // Avoid rebuilding the labels on every tick (a source of UI stutter).
        if (StatusTitle.Text != title)
        {
            StatusTitle.Text = title;
        }

        if (StatusDetail.Text != detail)
        {
            StatusDetail.Text = detail;
        }

        var brush = (Brush)FindResource(brushKey);
        if (!ReferenceEquals(StatusDot.Fill, brush))
        {
            StatusDot.Fill = brush;
        }
    }

    private void AppendLog(string line)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(new Action<string>(AppendLog), line);
            return;
        }

        // The log is updated in batches (FlushLog): rewriting the text box on
        // every engine line made the UI hitch.
        _pendingLog.Enqueue($"{DateTime.Now:HH:mm:ss}  {line}");
    }

    private void FlushLog()
    {
        // Lines stay queued: nothing is lost while a selection is active.
        if (_pendingLog.Count == 0 || LogBox.SelectionLength > 0)
        {
            return;
        }

        var appended = 0;
        while (_pendingLog.Count > 0)
        {
            _logLines.Add(_pendingLog.Dequeue());
            appended++;
        }

        var trimmed = false;
        if (_logLines.Count > MaxLogLines)
        {
            _logLines.RemoveRange(0, _logLines.Count - MaxLogLines);
            trimmed = true;
        }

        if (trimmed || LogBox.Text.Length == 0)
        {
            // Trimming needs a full rewrite: it happens once per MaxLogLines new lines.
            LogBox.Text = string.Join(Environment.NewLine, _logLines);
        }
        else
        {
            // Appending one batch is much cheaper than reassigning Text: the box does not
            // re-parse the 200 lines it already holds.
            var addition = new StringBuilder(appended * 64);
            for (var i = _logLines.Count - appended; i < _logLines.Count; i++)
            {
                addition.Append(Environment.NewLine).Append(_logLines[i]);
            }

            LogBox.AppendText(addition.ToString());
        }

        LogBox.ScrollToEnd();
    }

    // ======================= Volume =======================

    /// <summary>Whole percent when the value is whole, one decimal otherwise: the slider is no
    /// longer rounded, so a position of 63.4 is reported as 63.4 and not 63.
    /// The current culture is used on purpose: a French Windows shows "63,4 %".</summary>
    private static string FormatVolume(double percent) =>
        percent.ToString("0.#", CultureInfo.CurrentCulture) + " %";

    private void SyncVolumeFromSystem()
    {
        if (!_audio.IsAvailable)
        {
            VolumeText.Text = "—";
            return;
        }

        _syncingVolume = true;
        try
        {
            var volume = _audio.Volume * 100;
            VolumeSlider.Value = Math.Clamp(volume, 0, 100);
            VolumeText.Text = FormatVolume(volume);
            MuteCheck.IsChecked = _audio.Muted;
        }
        finally
        {
            _syncingVolume = false;
        }
    }

    private void VolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_ready || _syncingVolume)
        {
            return;
        }

        // The exact slider position is pushed to the device: a mouse pixel on the track
        // is worth about 0.3 %, so rounding here used to throw that resolution away.
        _audio.Volume = e.NewValue / 100.0;
        VolumeText.Text = FormatVolume(e.NewValue);

        if (e.NewValue > 0 && _audio.Muted)
        {
            _audio.Muted = false;
            _syncingVolume = true;
            MuteCheck.IsChecked = false;
            _syncingVolume = false;
        }
    }

    /// <summary>Reflects in the UI a volume changed outside the application.</summary>
    private void SyncVolumeIfChanged()
    {
        // Without an output device the scalar reads 0: do not drag the slider to zero.
        if (!_audio.IsAvailable || VolumeSlider.IsMouseCaptureWithin)
        {
            return;
        }

        var volume = _audio.Volume * 100;
        var muted = _audio.Muted;

        // 0.5 % instead of 0.75: a genuine 1 % change made from the Windows mixer is no
        // longer swallowed, and the comparison is done on the real value, not a rounded one.
        if (Math.Abs(VolumeSlider.Value - volume) < 0.5 && MuteCheck.IsChecked == muted)
        {
            return;
        }

        _syncingVolume = true;
        try
        {
            VolumeSlider.Value = Math.Clamp(volume, 0, 100);
            VolumeText.Text = FormatVolume(volume);
            MuteCheck.IsChecked = muted;
        }
        finally
        {
            _syncingVolume = false;
        }
    }

    /// <summary>
    /// Mouse wheel: 1 % per notch, 0.5 % with Shift held. Arrow keys already move by
    /// SmallChange (1 %) once the slider has focus.
    /// </summary>
    private void VolumeSlider_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (!_ready)
        {
            return;
        }

        var step = (Keyboard.Modifiers & ModifierKeys.Shift) != 0 ? 0.5 : 1.0;
        var next = Math.Clamp(VolumeSlider.Value + (e.Delta > 0 ? step : -step), 0, 100);
        VolumeSlider.Value = next;
        e.Handled = true;
    }

    private void Mute_Changed(object sender, RoutedEventArgs e)
    {
        if (!_ready || _syncingVolume)
        {
            return;
        }

        _audio.Muted = MuteCheck.IsChecked == true;
    }

    // ======================= Actions =======================

    /// <summary>
    /// Runs a stop/start action on a worker thread. Stopping uxplay waits for the process
    /// to exit (up to 3 s): on the UI thread that froze the window on every quality change,
    /// disconnect, recording toggle and rename.
    /// </summary>
    private async Task RunEngineActionAsync(Action action, string? log = null)
    {
        if (_restarting)
        {
            return;
        }

        _restarting = true;
        UpdateControls();
        try
        {
            await Task.Run(action);
            if (log is not null)
            {
                AppendLog(log);
            }
        }
        catch (Exception ex)
        {
            AppendLog("Engine action failed: " + ex.Message);
        }
        finally
        {
            _restarting = false;
            RefreshState();
        }
    }

    private async void StartStop_Click(object sender, RoutedEventArgs e)
    {
        if (_engine.ProcessId is not null)
        {
            await RunEngineActionAsync(() => _engine.Stop(), "Reception stopped.");
            return;
        }

        await RunEngineActionAsync(() => _engine.Start());
    }

    private async void Disconnect_Click(object sender, RoutedEventArgs e)
    {
        _mirrorHwnd = IntPtr.Zero;
        await RunEngineActionAsync(() => _engine.DisconnectClient(),
            "Disconnected: AirPlay session closed, receiver restarted.");
    }

    private void Fullscreen_Click(object sender, RoutedEventArgs e)
    {
        if (_mirrorHwnd == IntPtr.Zero)
        {
            AppendLog("No active mirror window.");
            return;
        }

        MirrorWindow.ToggleFullscreen(_mirrorHwnd);

        var fullscreen = MirrorWindow.IsFullscreen(_mirrorHwnd);
        if (!fullscreen)
        {
            // Back to a window: reapply the device shape right away.
            _portraitFixes = 0;
            if (_settings.FitIPhoneWindow)
            {
                MirrorWindow.ApplyAspect(_mirrorHwnd, _mirrorAspect);
            }
        }

        var (width, height) = MirrorWindow.SizeOf(_mirrorHwnd);
        AppendLog(fullscreen
            ? $"Mirror in full screen ({width}x{height})."
            : $"Mirror back in a window ({width}x{height}).");
    }

    private void Fit_Changed(object sender, RoutedEventArgs e)
    {
        if (!_ready)
        {
            return;
        }

        _settings.FitIPhoneWindow = FitCheck.IsChecked == true;
        _settings.Save();
        _portraitFixes = 0;

        if (_mirrorHwnd != IntPtr.Zero && _settings.FitIPhoneWindow)
        {
            MirrorWindow.ApplyAspect(_mirrorHwnd, _mirrorAspect);
        }
    }

    /// <summary>
    /// Screenshot of the mirror window, written to Pictures\AirMirror. Capturing is slow
    /// (PrintWindow plus a possible screen fallback), so it runs off the UI thread.
    /// </summary>
    private void Capture_Click(object sender, RoutedEventArgs e)
    {
        var hwnd = _mirrorHwnd;
        if (hwnd == IntPtr.Zero)
        {
            AppendLog("Screenshot: no active mirror window.");
            return;
        }

        CaptureButton.IsEnabled = false;
        Task.Run(() =>
        {
            var path = ScreenCapture.CaptureClientArea(hwnd, out var error);
            Dispatcher.BeginInvoke(new Action(() =>
            {
                AppendLog(path is not null
                    ? $"Screenshot saved: {path}"
                    : $"Screenshot failed: {error}.");
                CaptureButton.IsEnabled = _mirrorHwnd != IntPtr.Zero;
            }));
        });
    }

    private void TopMost_Changed(object sender, RoutedEventArgs e)
    {
        _settings.KeepMirrorOnTop = TopMostCheck.IsChecked == true;
        _settings.Save();
        MirrorWindow.SetTopMost(_mirrorHwnd, _settings.KeepMirrorOnTop);
    }

    private void NameBox_LostFocus(object sender, KeyboardFocusChangedEventArgs e) => ApplyDeviceName();

    private void NameBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            ApplyDeviceName();
            Keyboard.ClearFocus();
        }
    }

    private void ApplyDeviceName()
    {
        var name = NameBox.Text.Trim();
        if (name.Length == 0 || name == _settings.DeviceName)
        {
            return;
        }

        _settings.DeviceName = name;
        _settings.Save();

        if (_engine.ProcessId is not null && _mirrorHwnd == IntPtr.Zero)
        {
            // The name is announced when the engine starts: restart it cold.
            _ = RunEngineActionAsync(() => _engine.Restart(), $"Receiver name: \"{name}\".");
        }
        else if (_engine.ProcessId is not null)
        {
            // A session is running and restarting would end it: the name is only announced
            // at engine start, so be explicit instead of leaving the box silently out of sync.
            AppendLog($"Name \"{name}\" saved: it is announced on the next connection.");
        }
    }

    private void Firewall_Click(object sender, RoutedEventArgs e)
    {
        if (_packaged)
        {
            AppendLog("Firewall: the inbound rules are provided by the MSIX package.");
            return;
        }

        _enginePath ??= EngineLocator.Find(_settings.EnginePath);
        var exe = _enginePath;
        if (exe is null)
        {
            AppendLog("Engine not found: firewall not configured.");
            return;
        }

        // Profile Any: a home Wi-Fi is very often classified "Public" by Windows,
        // and a rule limited to "Private" would then have no effect.
        var command =
            $"New-NetFirewallRule -DisplayName 'AirMirror (UxPlay)' -Direction Inbound " +
            $"-Program '{exe}' -Action Allow -Profile Any -Protocol Any -ErrorAction Stop";

        try
        {
            var psi = new ProcessStartInfo("powershell.exe")
            {
                UseShellExecute = true,
                Verb = "runas"
            };
            psi.ArgumentList.Add("-NoProfile");
            psi.ArgumentList.Add("-Command");
            psi.ArgumentList.Add(command);

            Process.Start(psi);
            AppendLog("UAC prompt requested: accept it so the iPhone can see this PC.");
        }
        catch (Exception ex)
        {
            AppendLog("Firewall: " + ex.Message);
        }
    }

    // ======================= Window =======================

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left)
        {
            return;
        }

        try
        {
            // DragMove throws if the button is released too quickly.
            DragMove();
        }
        catch (InvalidOperationException)
        {
        }
    }

    private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        _settings.Save();
        _timer.Stop();
        _engine.Dispose();
        _audio.Dispose();
        base.OnClosing(e);
    }
}
