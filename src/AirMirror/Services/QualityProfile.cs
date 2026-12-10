using System.Linq;

namespace AirMirror.Services;

/// <summary>
/// Video quality profile: the frame rate and resolution requested from the iPhone
/// by UxPlay (<c>-fps</c>, <c>-s</c>). The higher they are, the higher the H.264
/// bitrate: a weak Wi-Fi saturates and the picture stutters.
/// </summary>
public sealed record QualityProfile(string Id, string Label, string Resolution, int Fps)
{
    public string Short => Fps > 0 ? $"{Resolution} @ {Fps} fps" : "automatic";

    /// <summary>Profiles offered in the UI (the id is stored in the settings).</summary>
    public static readonly QualityProfile[] All =
    {
        new("auto", "Automatic (based on Wi-Fi)", "", 0),
        new("fluid", "Fluid — 1080p 60 fps", "1920x1080", 60),
        new("minimal", "Responsive — 720p 60 fps", "1280x720", 60),
        new("balanced", "Balanced — 1080p 30 fps", "1920x1080", 30),
        new("eco", "Eco — 720p 30 fps", "1280x720", 30)
    };

    public static QualityProfile ById(string? id)
    {
        return All.FirstOrDefault(p => p.Id == id) ?? All[0];
    }

    /// <summary>
    /// Recommended profile from a network measurement. Frame rate (motion
    /// smoothness) is favoured as long as the link supports it, then resolution
    /// is lowered before going below 60 fps.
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
