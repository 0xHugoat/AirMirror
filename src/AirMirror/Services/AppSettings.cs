using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace AirMirror.Services;

/// <summary>Paramètres persistés dans %APPDATA%\AirMirror\settings.json.</summary>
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
    /// Profil de qualité : "auto", "fluid", "minimal", "balanced", "eco",
    /// ou vide / "custom" pour utiliser Resolution/Fps tels quels (ancien format).
    /// </summary>
    public string Quality { get; set; } = "";

    /// <summary>Profil retenu par la dernière mesure réseau (mode automatique).</summary>
    public string AutoProfile { get; set; } = "";

    /// <summary>Décodeur H.264 forcé ("" = d3d11 si dispo, sinon decodebin).</summary>
    public string VideoDecoder { get; set; } = "";

    /// <summary>
    /// true = pas de synchronisation par horodatage (<c>-vsync no</c>) : latence
    /// minimale mais la gigue du réseau se voit dans l'image.
    /// false (défaut) = image cadencée par les horodatages : plus fluide.
    /// </summary>
    public bool LowLatency { get; set; }

    public bool UsesCustomQuality => Quality is "" or "custom";

    /// <summary>Profil effectif (le mode automatique est résolu par la mesure réseau).</summary>
    public QualityProfile EffectiveProfile => UsesCustomQuality
        ? new QualityProfile("custom", "Personnalisé", Resolution, Fps)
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

            return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(file),
                       new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
                   ?? new AppSettings();
        }
        catch
        {
            return new AppSettings();
        }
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
            // Paramètres non critiques : on ignore une erreur d'écriture.
        }
    }

    /// <summary>Arguments passés à uxplay.exe.</summary>
    public List<string> BuildEngineArguments(string? decoder = null)
    {
        var name = string.IsNullOrWhiteSpace(DeviceName) ? Environment.MachineName : DeviceName.Trim();
        var port = Port is >= 1024 and <= 65532 ? Port : 47100;

        var args = new List<string>
        {
            "-n", name,
            // Ports fixes : nécessaires pour que la règle de pare-feu soit stable.
            "-p", port.ToString(),
            // Rendu vidéo fenêtré (jamais plein écran au démarrage).
            "-vs", VideoSink,
            "-as", AudioSink,
            // Cadence et résolution demandées à l'iPhone (profil de qualité).
            "-s", EffectiveResolution,
            "-fps", EffectiveFps.ToString(),
            // L'iPhone renvoie ses statistiques de flux (images/s réelles) au moteur.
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
