using System.Linq;

namespace AirMirror.Services;

/// <summary>
/// Profil de qualité vidéo : la cadence et la résolution demandées à l'iPhone
/// par UxPlay (<c>-fps</c>, <c>-s</c>). Plus elles sont hautes, plus le débit
/// H.264 est élevé : un Wi-Fi faible sature et l'image saccade.
/// </summary>
public sealed record QualityProfile(string Id, string Label, string Resolution, int Fps)
{
    public string Short => Fps > 0 ? $"{Resolution} @ {Fps} i/s" : "automatique";

    /// <summary>Profils proposés dans l'interface (l'id est stocké dans les paramètres).</summary>
    public static readonly QualityProfile[] All =
    {
        new("auto", "Automatique (selon le Wi-Fi)", "", 0),
        new("fluid", "Fluide — 1080p 60 i/s", "1920x1080", 60),
        new("minimal", "Réactif — 720p 60 i/s", "1280x720", 60),
        new("balanced", "Équilibré — 1080p 30 i/s", "1920x1080", 30),
        new("eco", "Économique — 720p 30 i/s", "1280x720", 30)
    };

    public static QualityProfile ById(string? id)
    {
        return All.FirstOrDefault(p => p.Id == id) ?? All[0];
    }

    /// <summary>
    /// Profil conseillé d'après une mesure réseau. On privilégie la cadence
    /// (fluidité du mouvement) tant que le lien le supporte, puis on descend la
    /// résolution avant de descendre sous 60 i/s.
    /// </summary>
    public static string Recommend(NetworkSample sample)
    {
        if (sample.LossPercent >= 3 || sample.JitterMs >= 30 || sample.AvgMs >= 80 || sample.LinkMbps < 40)
        {
            return "eco";
        }

        if (sample.LossPercent > 0 || sample.JitterMs >= 18 || sample.AvgMs >= 40 || sample.LinkMbps < 200)
        {
            return "minimal";
        }

        if (sample.JitterMs >= 10 || sample.AvgMs >= 20 || sample.LinkMbps < 450)
        {
            return "balanced";
        }

        return "fluid";
    }
}
