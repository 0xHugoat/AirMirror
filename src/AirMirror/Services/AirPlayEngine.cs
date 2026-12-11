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
/// Drives the uxplay.exe process: the engine is what really speaks the AirPlay
/// protocol (mDNS discovery, FairPlay, H.264, AAC).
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
    private readonly EngineLog.StreamStatsParser _stats = new();
    private DateTime _startedAt;

    public AirPlayEngine(AppSettings settings)
    {
        _settings = settings;
    }

    public event Action<string>? LogReceived;
    public event Action? Changed;

    /// <summary>Source video size announced by the client (width, height).</summary>
    public event Action<int, int>? SourceGeometry;

    public EngineState State { get; private set; } = EngineState.Stopped;
    public int? ProcessId => _process is { HasExited: false } p ? p.Id : null;
    public string? EnginePath { get; private set; }

    
    public string ServerName => string.IsNullOrWhiteSpace(_settings.DeviceName)
        ? Environment.MachineName
        : _settings.DeviceName.Trim();

    /// <summary>
    /// State update fed by the UI (mirror window detection).
    /// No event here: the caller already refreshes its UI, raising one would
    /// cause a refresh loop.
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

        // The fallback (autovideosink + decodebin) only makes sense for the
        // attempt that failed: without this reset, a whole session would stay on
        // non-accelerated software decoding after a startup incident.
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

        // The MSYS2 binary needs its DLLs (GStreamer, OpenSSL, plist...).
        var gstBin = EngineLocator.GStreamerBinDirectory(path);
        psi.Environment["PATH"] = gstBin + ";" + (Environment.GetEnvironmentVariable("PATH") ?? "");

        // Plugins shipped next to the engine: GStreamer is pointed at that folder
        // only, so a local MSYS2 install can neither help nor get in the way.
        if (EngineLocator.GStreamerPluginDirectory(path) is { } gstPlugins)
        {
            psi.Environment["GST_PLUGIN_SYSTEM_PATH_1_0"] = gstPlugins;
            psi.Environment["GST_PLUGIN_PATH_1_0"] = gstPlugins;
        }

        // Explicit hardware decoding (d3d11) unless asked otherwise: it is what
        // guarantees a smooth picture at 1080p60.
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
                Log("Could not start uxplay.exe.");
                State = EngineState.Stopped;
                Changed?.Invoke();
                return;
            }

            _process = process;
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            State = EngineState.Listening;
            Log($"Engine started: {path} (name \"{ServerName}\", ports {_settings.Port}-{_settings.Port + 2}, " +
                $"{_settings.EffectiveResolution} @ {_settings.EffectiveFps} fps, decoder {decoder})");
            _ = VerifyPortsAsync(process);
        }
        catch (Exception ex)
        {
            Log("Engine start error: " + ex.Message);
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
                    // uxplay has no stop command: terminate the process.
                    process.Kill(entireProcessTree: true);
                    process.WaitForExit(3000);
                }
            }
            catch
            {
                // Process already exited.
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
    /// Forced client disconnect: the AirPlay session belongs to the engine, so it
    /// is ended by restarting the receiver. The iPhone then shows "Screen
    /// Mirroring" as stopped.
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
    /// A few seconds after startup, checks that the engine really opened its
    /// sockets. Without mDNS (UDP 5353) the iPhone does not see the PC, and uxplay
    /// does not report it: this check is the only clue available.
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

        // Binding port 5353 is a race with the other mDNS responders on the
        // machine: when the engine loses, it stays alive but invisible to the
        // iPhone, with no error message. Retry instead of letting it go.
        if (_mdnsRetries < 2)
        {
            _mdnsRetries++;
            Log($"mDNS unavailable (port 5353 already taken by {PortCheck.MdnsOwners(process.Id)}): " +
                $"restarting the engine ({_mdnsRetries}/2).");
            Restart();
            return;
        }

        Log(PortCheck.FailureHint);
        if (!ok)
        {
            Log($"Ports still missing after {_mdnsRetries} restarts.");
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
            // The configured videosink or decoder does not exist in this
            // GStreamer: retry once with the automatic choices.
            _retriedWithFallbackSink = true;
            _preferredSink ??= _settings.VideoSink;
            _preferredDecoder ??= _settings.VideoDecoder;
            Log($"The videosink \"{_settings.VideoSink}\" failed, retrying with autovideosink.");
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

        Log("The engine stopped.");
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

        var text = line.TrimEnd();

        // The device's statistics plist is ~40 XML lines per second: eaten here, replaced
        // by one summary line, so the log stays readable and the UI stays cheap.
        if (_stats.Feed(text, out var summary))
        {
            if (summary is not null)
            {
                LogReceived?.Invoke(summary);
            }

            return;
        }

        if (EngineLog.TryParseGeometry(text, out var width, out var height))
        {
            SourceGeometry?.Invoke(width, height);
        }

        LogReceived?.Invoke(text);
    }

    public void Dispose() => Stop();
}
