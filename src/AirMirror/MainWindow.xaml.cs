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

        // Sur un écran bas (ou avec une mise à l'échelle élevée), la fenêtre
        // dépasserait de l'écran : on la borne à l'espace de travail.
        var workArea = SystemParameters.WorkArea;
        var maxHeight = Math.Max(560, workArea.Height - 24);
        if (Height > maxHeight)
        {
            Height = maxHeight;
        }

        SyncVolumeFromSystem();
        _ready = true;

        AppendLog($"AirMirror prêt. Périphérique audio par défaut : {(_audio.IsAvailable ? "détecté" : "absent")}.");

        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _timer.Tick += (_, _) => RefreshState();
        _timer.Start();

        // Le récepteur démarre tout seul : le PC est visible dès l'ouverture.
        // En mode automatique, le Wi-Fi est mesuré avant de choisir le profil.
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

        if (_settings.Quality == "auto")
        {
            await RefreshAutoProfileAsync(log: false);
        }

        _engine.Start();
        RefreshState();
    }

    // ======================= État =======================

    private void RefreshState()
    {
        _tick++;

        // La recherche du moteur ne tourne plus à chaque tick (elle parcourt le PATH).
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
            var hwnd = MirrorWindow.Find(processId);
            if (hwnd != _mirrorHwnd)
            {
                _mirrorHwnd = hwnd;
                _portraitFixes = 0;

                if (hwnd != IntPtr.Zero)
                {
                    MirrorWindow.SetTitle(hwnd, $"Miroir iPhone — {_engine.ServerName}");
                    MirrorWindow.SetTopMost(hwnd, _settings.KeepMirrorOnTop);
                    AppendLog("Client connecté : fenêtre miroir détectée.");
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

    // ======================= Qualité et latence =======================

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

    /// <summary>Mode automatique : mesure le lien, en déduit un profil et l'applique.</summary>
    private async Task ApplyAutoQualityAsync()
    {
        var sample = await MeasureNetworkAsync();
        if (sample is null)
        {
            AppendLog("Profil automatique : réseau non mesurable, profil 1080p 60 i/s conservé.");
            ApplyQualityChange(_settings.EffectiveProfile.Short);
            return;
        }

        _settings.AutoProfile = QualityProfile.Recommend(sample);
        _settings.Save();
        UpdateQualityNote();
        AppendLog($"Profil automatique : {Describe(sample)} → {_settings.EffectiveProfile.Short}.");
        ApplyQualityChange(_settings.EffectiveProfile.Short);
    }

    private async Task MeasureDuringSessionAsync()
    {
        // Laisse la première image et le flux vidéo s'établir avant de tester.
        await Task.Delay(3000);
        if (_mirrorHwnd == IntPtr.Zero)
        {
            return;
        }

        if (await RefreshAutoProfileAsync(log: true))
        {
            AppendLog("Nouvelle cadence retenue : elle sera demandée à la prochaine recopie (bouton « Déconnecter »).");
        }
    }

    /// <summary>Mesure réseau et mémorise le profil conseillé. Renvoie true si le profil change.</summary>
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
                ? $"Wi-Fi : {Describe(sample)} → profil {_settings.EffectiveProfile.Short} (à la prochaine connexion)."
                : $"Wi-Fi : {Describe(sample)} → profil {_settings.EffectiveProfile.Short} confirmé.");
        }

        return changed;
    }

    /// <summary>
    /// Applique cadence/résolution. UxPlay ne les change pas à chaud : il faut
    /// relancer le moteur, ce qui coupe la recopie en cours.
    /// </summary>
    private void ApplyQualityChange(string label)
    {
        if (_engine.ProcessId is null)
        {
            AppendLog($"Qualité vidéo : {label} (au démarrage de la réception).");
            return;
        }

        if (_mirrorHwnd != IntPtr.Zero)
        {
            AppendLog($"Qualité vidéo : {label} — appliquée à la prochaine connexion de l'iPhone.");
            return;
        }

        _engine.Restart();
        _portraitFixes = 0;
        AppendLog($"Qualité vidéo : {label} — moteur relancé.");
        RefreshState();
    }

    private async Task<NetworkSample?> MeasureNetworkAsync()
    {
        if (_measuring)
        {
            return _lastSample;
        }

        _measuring = true;
        NetworkDetail.Text = "Mesure en cours…";
        try
        {
            var sample = await QualityProbe.MeasureAsync(_settings.Port);
            _lastSample = sample;
            UpdateNetworkCard(sample);
            return sample;
        }
        catch (Exception ex)
        {
            AppendLog("Mesure réseau impossible : " + ex.Message);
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
            NetworkTitle.Text = "Réseau indisponible";
            NetworkDetail.Text = "Aucune passerelle ni session AirPlay à mesurer.";
            return;
        }

        NetworkTitle.Text = sample.IsClient
            ? $"iPhone {sample.Peer}"
            : $"Box / passerelle {sample.Peer}";

        if (sample.AvgMs <= 0)
        {
            NetworkDetail.Text =
                $"Pas de réponse (perte {sample.LossPercent:0} %) • {LinkText(sample)}. " +
                "L'iPhone peut ignorer le ping : la mesure vers la box reste fiable.";
            return;
        }

        var jitter = sample.JitterMs > 0 ? $"gigue {sample.JitterMs:0.0} ms" : "gigue nulle";
        var loss = sample.LossPercent > 0 ? $"{sample.LossPercent:0} % de perte" : "aucune perte";
        NetworkDetail.Text =
            $"Latence {sample.AvgMs:0} ms (min {sample.MinMs:0}, max {sample.MaxMs:0}, {jitter}) • {loss} • {LinkText(sample)}";
    }

    private static string LinkText(NetworkSample sample) => sample.LinkMbps > 0
        ? $"{(sample.Wireless ? "Wi-Fi" : "lien")} {sample.LinkMbps:0} Mbit/s"
        : "débit inconnu";

    private static string Describe(NetworkSample sample) => sample.AvgMs > 0
        ? $"{sample.AvgMs:0} ms, gigue {sample.JitterMs:0.0} ms, perte {sample.LossPercent:0} %, {LinkText(sample)}"
        : $"aucune réponse, perte {sample.LossPercent:0} %, {LinkText(sample)}";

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

            AppendLog($"Mesure : {Describe(sample)} → conseillé {QualityProfile.ById(recommended).Short}" +
                      (_settings.Quality == "auto" ? " (appliqué à la prochaine connexion)." : "."));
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
        ApplyQualityChange(_settings.LowLatency ? "latence minimale" : "fluidité prioritaire");
    }

    /// <summary>
    /// Maintient la fenêtre miroir au format iPhone. GStreamer redimensionne sa
    /// fenêtre à l'arrivée de la première image (et à chaque rotation) : un seul
    /// dimensionnement au moment de la découverte ne tient pas.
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

        // On arrête de nous battre avec un redimensionnement manuel au bout de
        // quelques tentatives, sauf si la fenêtre redevient démesurée (rotation).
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
                AppendLog($"Fenêtre miroir au format iPhone ({width}x{height}).");
            }
        }
    }

    private void UpdateControls()
    {
        var running = _engine.ProcessId is not null;
        var connected = _mirrorHwnd != IntPtr.Zero;

        var startText = running ? "Arrêter la réception" : "Démarrer la réception";
        if (!Equals(StartButton.Content, startText))
        {
            StartButton.Content = startText;
        }

        DisconnectButton.IsEnabled = running;
        FullscreenButton.IsEnabled = connected;
        FirewallButton.IsEnabled = _enginePath is not null;
    }

    private void UpdateStatus()
    {
        var running = _engine.ProcessId is not null;
        var connected = _mirrorHwnd != IntPtr.Zero;

        if (_enginePath is null)
        {
            SetStatus("Moteur introuvable", "MutedBrush",
                "Installez le moteur AirPlay (uxplay.exe) pour activer la réception.");
        }
        else if (!running)
        {
            SetStatus("Récepteur arrêté", "MutedBrush",
                "Démarrez la réception : ce PC apparaîtra dans « Recopie de l'écran » sur l'iPhone.");
        }
        else if (!connected)
        {
            SetStatus("Prêt — en attente de l'iPhone", "AccentBrush",
                $"Appareil : « {_engine.ServerName} » • ports {_settings.Port}-{_settings.Port + 2} • même Wi-Fi requis.");
        }
        else
        {
            SetStatus("iPhone connecté", "OkBrush",
                "Miroir affiché dans sa fenêtre. « Plein écran » pour l'agrandir.");
        }
    }

    private void SetStatus(string title, string brushKey, string detail)
    {
        // Évite de reconstruire les libellés à chaque tick (source de saccades UI).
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

        // Le journal est mis à jour par lots (FlushLog) : réécrire la zone de
        // texte à chaque ligne du moteur provoquait des à-coups de l'interface.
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

    /// <summary>Reflète dans l'interface un volume modifié hors de l'application.</summary>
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
            AppendLog("Réception arrêtée.");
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
        AppendLog("Déconnexion : session AirPlay coupée, récepteur relancé.");
        RefreshState();
    }

    private void Fullscreen_Click(object sender, RoutedEventArgs e)
    {
        if (_mirrorHwnd == IntPtr.Zero)
        {
            AppendLog("Aucune fenêtre miroir active.");
            return;
        }

        MirrorWindow.ToggleFullscreen(_mirrorHwnd);

        var fullscreen = MirrorWindow.IsFullscreen(_mirrorHwnd);
        if (!fullscreen)
        {
            // Retour en fenêtre : on réapplique tout de suite le format iPhone.
            _portraitFixes = 0;
            if (_settings.FitIPhoneWindow)
            {
                MirrorWindow.ApplyPortrait(_mirrorHwnd);
            }
        }

        var (width, height) = MirrorWindow.SizeOf(_mirrorHwnd);
        AppendLog(fullscreen
            ? $"Miroir en plein écran ({width}x{height})."
            : $"Miroir de nouveau en fenêtre ({width}x{height}).");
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
            // Le nom est annoncé au démarrage du moteur : on relance à froid.
            _engine.Restart();
            AppendLog($"Nom du récepteur : « {name} ».");
        }
    }

    private void Firewall_Click(object sender, RoutedEventArgs e)
    {
        _enginePath ??= EngineLocator.Find(_settings.EnginePath);
        var exe = _enginePath;
        if (exe is null)
        {
            AppendLog("Moteur introuvable : pare-feu non configuré.");
            return;
        }

        // Profile Any : un Wi-Fi domestique est très souvent classé « Public » par
        // Windows, et une règle limitée à « Private » n'aurait alors aucun effet.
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
            AppendLog("Autorisation UAC demandée : acceptez pour que l'iPhone voie ce PC.");
        }
        catch (Exception ex)
        {
            AppendLog("Pare-feu : " + ex.Message);
        }
    }

    // ======================= Fenêtre =======================

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left)
        {
            return;
        }

        try
        {
            // DragMove lève une exception si le bouton est relâché trop vite.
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
        base.OnClosing(e);
    }
}
