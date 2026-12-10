using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;

namespace AirMirror.Services;

public enum EngineState
{
    Stopped,
    Starting,
    Listening,
    Streaming
}

/// <summary>
/// Pilote le processus uxplay.exe : c'est le moteur qui parle réellement le
/// protocole AirPlay (découverte mDNS, FairPlay, H.264, AAC).
/// </summary>
public sealed class AirPlayEngine : IDisposable
{
    private readonly AppSettings _settings;
    private Process? _process;
    private bool _stopRequested;
    private bool _retriedWithFallbackSink;
    private bool _startingFallback;
    private int _mdnsRetries;
    private string? _preferredSink;
    private string? _preferredDecoder;
    private DateTime _startedAt;

    public AirPlayEngine(AppSettings settings)
    {
        _settings = settings;
    }

    public event Action<string>? LogReceived;
    public event Action? Changed;

    public EngineState State { get; private set; } = EngineState.Stopped;
    public int? ProcessId => _process is { HasExited: false } p ? p.Id : null;
    public string? EnginePath { get; private set; }
    public string ServerName => string.IsNullOrWhiteSpace(_settings.DeviceName)
        ? Environment.MachineName
        : _settings.DeviceName.Trim();

    /// <summary>
    /// Mise à jour de l'état par l'interface (détection de la fenêtre miroir).
    /// Pas d'événement ici : l'appelant rafraîchit déjà son interface, l'émettre
    /// provoquerait une boucle de rafraîchissement.
    /// </summary>
    public void SetClientConnected(bool connected)
    {
        if (State is EngineState.Stopped or EngineState.Starting)
        {
            return;
        }

        State = connected ? EngineState.Streaming : EngineState.Listening;
    }

    public void Start()
    {
        if (_process is { HasExited: false })
        {
            return;
        }

        // Le repli (autovideosink + decodebin) n'a de sens que pour la tentative
        // qui a échoué : sans cette remise en état, une session entière resterait
        // en décodage logiciel non accéléré après un incident au démarrage.
        if (!_startingFallback && _retriedWithFallbackSink)
        {
            if (_preferredSink is not null)
            {
                _settings.VideoSink = _preferredSink;
            }

            if (_preferredDecoder is not null)
            {
                _settings.VideoDecoder = _preferredDecoder;
            }

            _preferredSink = null;
            _preferredDecoder = null;
            _retriedWithFallbackSink = false;
        }

        var path = EngineLocator.Find(_settings.EnginePath);
        if (path is null)
        {
            State = EngineState.Stopped;
            Changed?.Invoke();
            return;
        }

        EnginePath = path;
        _stopRequested = false;
        _startedAt = DateTime.UtcNow;

        var psi = new ProcessStartInfo
        {
            FileName = path,
            WorkingDirectory = Path.GetDirectoryName(path) ?? ".",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        // Le binaire MSYS2 a besoin de ses DLL (GStreamer, OpenSSL, plist...).
        var gstBin = EngineLocator.GStreamerBinDirectory(path);
        psi.Environment["PATH"] = gstBin + ";" + (Environment.GetEnvironmentVariable("PATH") ?? "");

        // Décodage matériel explicite (d3d11) sauf demande contraire : c'est lui
        // qui garantit une image fluide en 1080p/60.
        var decoder = string.IsNullOrWhiteSpace(_settings.VideoDecoder)
            ? EngineLocator.PreferredDecoder(gstBin)
            : _settings.VideoDecoder;

        foreach (var arg in _settings.BuildEngineArguments(decoder))
        {
            psi.ArgumentList.Add(arg);
        }

        try
        {
            var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
            process.OutputDataReceived += (_, e) => Log(e.Data);
            process.ErrorDataReceived += (_, e) => Log(e.Data);
            process.Exited += (_, _) => OnProcessExited();

            if (!process.Start())
            {
                Log("Impossible de démarrer uxplay.exe.");
                State = EngineState.Stopped;
                Changed?.Invoke();
                return;
            }

            _process = process;
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            State = EngineState.Listening;
            Log($"Moteur démarré : {path} (nom « {ServerName} », ports {_settings.Port}-{_settings.Port + 2}, " +
                $"{_settings.EffectiveResolution} @ {_settings.EffectiveFps} i/s, décodeur {decoder})");
            _ = VerifyPortsAsync(process);
        }
        catch (Exception ex)
        {
            Log("Erreur de démarrage du moteur : " + ex.Message);
            State = EngineState.Stopped;
        }

        Changed?.Invoke();
    }

    public void Stop()
    {
        _stopRequested = true;

        var process = _process;
        _process = null;

        if (process is not null)
        {
            try
            {
                if (!process.HasExited)
                {
                    // uxplay ne gère pas de commande d'arrêt : on termine le processus.
                    process.Kill(entireProcessTree: true);
                    process.WaitForExit(3000);
                }
            }
            catch
            {
                // Processus déjà terminé.
            }
            finally
            {
                process.Dispose();
            }
        }

        State = EngineState.Stopped;
        Changed?.Invoke();
    }

    /// <summary>
    /// Déconnexion forcée du client : la session AirPlay appartient au moteur,
    /// on la coupe en redémarrant le récepteur. L'iPhone affiche alors
    /// « Recopie de l'écran » arrêtée.
    /// </summary>
    public void DisconnectClient()
    {
        var wasListening = State is EngineState.Listening or EngineState.Streaming;
        Stop();
        if (wasListening)
        {
            Start();
        }
    }

    public void Restart()
    {
        Stop();
        Start();
    }

    /// <summary>
    /// Quelques secondes après le démarrage, vérifie que le moteur a réellement
    /// ouvert ses sockets. Sans mDNS (UDP 5353) l'iPhone ne voit pas le PC, et
    /// uxplay ne le signale pas : ce contrôle est le seul indice disponible.
    /// </summary>
    private async Task VerifyPortsAsync(Process process)
    {
        await Task.Delay(2500);
        if (process.HasExited || !ReferenceEquals(process, _process))
        {
            return;
        }

        var (ok, text) = PortCheck.Describe(process.Id, _settings.Port);
        Log(text);

        if (PortCheck.MdnsBound(process.Id))
        {
            _mdnsRetries = 0;
            return;
        }

        // L'ouverture du port 5353 est une course avec les autres répondeurs mDNS
        // de la machine : quand le moteur perd, il reste vivant mais invisible pour
        // l'iPhone, sans message d'erreur. On retente plutôt que de laisser passer.
        if (_mdnsRetries < 2)
        {
            _mdnsRetries++;
            Log($"mDNS indisponible (port 5353 déjà pris par {PortCheck.MdnsOwners(process.Id)}) : " +
                $"relance du moteur ({_mdnsRetries}/2).");
            Restart();
            return;
        }

        Log(PortCheck.FailureHint);
        if (!ok)
        {
            Log($"Ports manquants malgré {_mdnsRetries} relances.");
        }
    }

    private void OnProcessExited()
    {
        if (_stopRequested)
        {
            return;
        }

        var lived = DateTime.UtcNow - _startedAt;
        var sinkFailed = _settings.VideoSink != "autovideosink" && lived < TimeSpan.FromSeconds(6);

        if (sinkFailed && !_retriedWithFallbackSink)
        {
            // Le videosink ou le décodeur configuré n'existe pas dans ce
            // GStreamer : on réessaie une fois avec les choix automatiques.
            _retriedWithFallbackSink = true;
            _preferredSink ??= _settings.VideoSink;
            _preferredDecoder ??= _settings.VideoDecoder;
            Log($"Le videosink « {_settings.VideoSink} » a échoué, nouvelle tentative avec autovideosink.");
            _settings.VideoSink = "autovideosink";
            _settings.VideoDecoder = "decodebin";
            _process = null;
            State = EngineState.Stopped;
            _startingFallback = true;
            try
            {
                Start();
            }
            finally
            {
                _startingFallback = false;
            }

            return;
        }

        Log("Le moteur s'est arrêté.");
        _process = null;
        State = EngineState.Stopped;
        Changed?.Invoke();
    }

    private void Log(string? line)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return;
        }

        LogReceived?.Invoke(line.TrimEnd());
    }

    public void Dispose() => Stop();
}
