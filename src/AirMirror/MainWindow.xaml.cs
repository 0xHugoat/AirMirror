using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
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
    private string? _enginePath;
    private int _tick;
    private int _portraitFixes;
    private bool _ready;
    private bool _syncingVolume;
    private bool _started;
    private bool _measuring;
    private bool _autoMeasurePending;
    private NetworkSample? _lastSample;
    private readonly bool _packaged = AppPackage.IsPackaged;

    public MainWindow()
    {
        _settings = AppSettings.Load();
        InitializeComponent();

        _engine = new AirPlayEngine(_settings);
        _engine.LogReceived += AppendLog;
        _engine.Changed += () => Dispatcher.BeginInvoke(new Action(RefreshState));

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
                    MirrorWindow.SetTitle(hwnd, $"iPhone mirror — {_engine.ServerName}");
                    MirrorWindow.SetTopMost(hwnd, _settings.KeepMirrorOnTop);
                    AppendLog("Client connected: mirror window found.");
                    _autoMeasurePending = _settings.Quality == "auto";
                }
            }

            EnforcePortraitWindow();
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

        _engine.Restart();
        _portraitFixes = 0;
        AppendLog($"Video quality: {label} — engine restarted.");
        RefreshState();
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
    /// Keeps the mirror window in the iPhone shape. GStreamer resizes its window
    /// when the first frame arrives (and on every rotation): sizing it once at
    /// discovery time does not hold.
    /// </summary>
    private void EnforcePortraitWindow()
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

        if (!MirrorWindow.IsPortraitSized(_mirrorHwnd, 14))
        {
            MirrorWindow.ApplyPortrait(_mirrorHwnd);
            _portraitFixes++;

            if (_portraitFixes <= 2)
            {
                var (width, height) = MirrorWindow.SizeOf(_mirrorHwnd);
                AppendLog($"iPhone-shaped mirror window ({width}x{height}).");
            }
        }
    }

    private void UpdateControls()
    {
        var running = _engine.ProcessId is not null;
        var connected = _mirrorHwnd != IntPtr.Zero;

        var startText = running ? "Stop receiving" : "Start receiving";
        if (!Equals(StartButton.Content, startText))
        {
            StartButton.Content = startText;
        }

        DisconnectButton.IsEnabled = running;
        FullscreenButton.IsEnabled = connected;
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
                "Start receiving: this PC will appear in \"Screen Mirroring\" on the iPhone.");
        }
        else if (!connected)
        {
            SetStatus("Ready — waiting for the iPhone", "AccentBrush",
                $"Device: \"{_engine.ServerName}\" • ports {_settings.Port}-{_settings.Port + 2} • same Wi-Fi required.");
        }
        else
        {
            SetStatus("iPhone connected", "OkBrush",
                "Mirror shown in its window. Use \"Full screen\" to enlarge it.");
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
        if (_pendingLog.Count == 0)
        {
            return;
        }

        while (_pendingLog.Count > 0)
        {
            _logLines.Add(_pendingLog.Dequeue());
        }

        if (_logLines.Count > MaxLogLines)
        {
            _logLines.RemoveRange(0, _logLines.Count - MaxLogLines);
        }

        LogBox.Text = string.Join(Environment.NewLine, _logLines);
        LogBox.ScrollToEnd();
    }

    // ======================= Volume =======================

    private void SyncVolumeFromSystem()
    {
        _syncingVolume = true;
        try
        {
            var volume = _audio.Volume * 100;
            VolumeSlider.Value = Math.Round(volume);
            VolumeText.Text = $"{Math.Round(volume)} %";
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

        _audio.Volume = e.NewValue / 100.0;
        VolumeText.Text = $"{Math.Round(e.NewValue)} %";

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
        if (VolumeSlider.IsMouseCaptureWithin)
        {
            return;
        }

        var volume = _audio.Volume * 100;
        var muted = _audio.Muted;
        if (Math.Abs(VolumeSlider.Value - volume) < 0.75 && MuteCheck.IsChecked == muted)
        {
            return;
        }

        _syncingVolume = true;
        try
        {
            VolumeSlider.Value = Math.Round(volume);
            VolumeText.Text = $"{Math.Round(volume)} %";
            MuteCheck.IsChecked = muted;
        }
        finally
        {
            _syncingVolume = false;
        }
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

    private void StartStop_Click(object sender, RoutedEventArgs e)
    {
        if (_engine.ProcessId is not null)
        {
            _engine.Stop();
            AppendLog("Reception stopped.");
        }
        else
        {
            _engine.Start();
        }

        RefreshState();
    }

    private void Disconnect_Click(object sender, RoutedEventArgs e)
    {
        _engine.DisconnectClient();
        _mirrorHwnd = IntPtr.Zero;
        AppendLog("Disconnected: AirPlay session closed, receiver restarted.");
        RefreshState();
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
            // Back to a window: reapply the iPhone shape right away.
            _portraitFixes = 0;
            if (_settings.FitIPhoneWindow)
            {
                MirrorWindow.ApplyPortrait(_mirrorHwnd);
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
            MirrorWindow.ApplyPortrait(_mirrorHwnd);
        }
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
            _engine.Restart();
            AppendLog($"Receiver name: \"{name}\".");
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
