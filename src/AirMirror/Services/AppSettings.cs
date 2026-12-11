using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace AirMirror.Services;

/// <summary>Settings persisted in %APPDATA%\AirMirror\settings.json.</summary>
public sealed class AppSettings
{
    public string DeviceName { get; set; } = Environment.MachineName;
    public int Port { get; set; } = 47100;
    public string EnginePath { get; set; } = "";
    public string VideoSink { get; set; } = "d3d11videosink force-aspect-ratio=true";
    public string AudioSink { get; set; } = "wasapisink";
    public string Resolution { get; set; } = "1920x1080";
    public int Fps { get; set; } = 60;
    public bool KeepMirrorOnTop { get; set; }
    public bool FitIPhoneWindow { get; set; } = true;

    /// <summary>
    /// Quality profile: "auto", "fluid", "minimal", "balanced", "eco",
    /// or empty / "custom" to use Resolution/Fps as they are (legacy format).
    /// </summary>
    public string Quality { get; set; } = "";

    /// <summary>Profile chosen by the last network measurement (automatic mode).</summary>
    public string AutoProfile { get; set; } = "";

    /// <summary>Forced H.264 decoder ("" = d3d11 if available, otherwise decodebin).</summary>
    public string VideoDecoder { get; set; } = "";

    /// <summary>
    /// true = no timestamp synchronisation (<c>-vsync no</c>): minimum latency
    /// but network jitter shows in the picture.
    /// false (default) = frame timed by timestamps: smoother.
    /// </summary>
    public bool LowLatency { get; set; }

    public bool UsesCustomQuality => Quality is "" or "custom";

    /// <summary>Effective profile (automatic mode is resolved by the network measurement).</summary>
    public QualityProfile EffectiveProfile => UsesCustomQuality
        ? new QualityProfile("custom", "Custom", Resolution, Fps)
        : QualityProfile.ById(Quality == "auto"
            ? (string.IsNullOrEmpty(AutoProfile) ? "fluid" : AutoProfile)
            : Quality);

    public string EffectiveResolution => UsesCustomQuality ? Resolution : EffectiveProfile.Resolution;

    public int EffectiveFps => UsesCustomQuality ? Fps : EffectiveProfile.Fps;

    private static string FilePath
    {
        get
        {
            var dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "AirMirror");
            Directory.CreateDirectory(dir);
            return Path.Combine(dir, "settings.json");
        }
    }

    public static AppSettings Load(string? path = null)
    {
        try
        {
            var file = path ?? FilePath;
            if (!File.Exists(file))
            {
                return new AppSettings();
            }

            var settings = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(file),
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });

            return (settings ?? new AppSettings()).Normalize();
        }
        catch
        {
            return new AppSettings();
        }
    }

    /// <summary>
    /// A hand-edited settings.json can contain nulls. They used to surface as a crash at
    /// startup (<c>Quality.Length</c>) or as a failed engine start (<c>-vs null</c>), so
    /// every string is put back to a usable default when the file is read.
    /// </summary>
    private AppSettings Normalize()
    {
        DeviceName = string.IsNullOrWhiteSpace(DeviceName) ? Environment.MachineName : DeviceName;
        EnginePath = string.IsNullOrEmpty(EnginePath) ? string.Empty : EnginePath;
        VideoSink = string.IsNullOrWhiteSpace(VideoSink)
            ? "d3d11videosink force-aspect-ratio=true"
            : VideoSink;
        AudioSink = string.IsNullOrWhiteSpace(AudioSink) ? "wasapisink" : AudioSink;
        Resolution = string.IsNullOrWhiteSpace(Resolution) ? "1920x1080" : Resolution;
        Quality = string.IsNullOrEmpty(Quality) ? string.Empty : Quality;
        AutoProfile = string.IsNullOrEmpty(AutoProfile) ? string.Empty : AutoProfile;
        VideoDecoder = string.IsNullOrEmpty(VideoDecoder) ? string.Empty : VideoDecoder;
        return this;
    }

    public void Save(string? path = null)
    {
        try
        {
            var file = path ?? FilePath;
            File.WriteAllText(file, JsonSerializer.Serialize(this,
                new JsonSerializerOptions { WriteIndented = true }));
        }
        catch
        {
            // Settings are not critical: an I/O error is ignored.
        }
    }

    /// <summary>Arguments passed to uxplay.exe.</summary>
    /// <param name="decoder">Forced H.264 decoder (<c>-vd</c>), null to let the engine choose.</param>
    public List<string> BuildEngineArguments(string? decoder = null)
    {
        var name = string.IsNullOrWhiteSpace(DeviceName) ? Environment.MachineName : DeviceName.Trim();
        var port = Port is >= 1024 and <= 65532 ? Port : 47100;

        var args = new List<string>
        {
            "-n", name,
            // Fixed ports: required so the firewall rule stays valid.
            "-p", port.ToString(),
            // Windowed video output (never full screen at startup).
            "-vs", VideoSink,
            "-as", AudioSink,
            // Frame rate and resolution requested from the iPhone (quality profile).
            "-s", EffectiveResolution,
            "-fps", EffectiveFps.ToString(),
            // The iPhone sends its stream statistics (actual frames/s) to the engine.
            "-FPSdata"
        };

        if (!string.IsNullOrWhiteSpace(decoder))
        {
            args.Add("-vd");
            args.Add(decoder);
        }

        args.Add("-vsync");
        if (LowLatency)
        {
            args.Add("no");
        }

        return args;
    }
}
