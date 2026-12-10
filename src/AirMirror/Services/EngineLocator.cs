using System;
using System.IO;
using System.Linq;

namespace AirMirror.Services;

/// <summary>Localise uxplay.exe (moteur AirPlay) sur la machine.</summary>
public static class EngineLocator
{
    public static string? Find(string? overridePath)
    {
        foreach (var candidate in EnumerateCandidates(overridePath))
        {
            if (!string.IsNullOrWhiteSpace(candidate) && File.Exists(candidate))
            {
                return Path.GetFullPath(candidate);
            }
        }

        return null;
    }

    private static System.Collections.Generic.IEnumerable<string?> EnumerateCandidates(string? overridePath)
    {
        yield return overridePath;

        var baseDir = AppContext.BaseDirectory;

        // 1. Moteur livré avec l'application.
        yield return Path.Combine(baseDir, "engine", "uxplay.exe");
        yield return Path.Combine(baseDir, "uxplay.exe");

        // 2. Dossier "engine\" du dépôt (exécution depuis bin\Debug\...).
        var dir = new DirectoryInfo(baseDir);
        for (var i = 0; i < 8 && dir is not null; i++, dir = dir.Parent)
        {
            yield return Path.Combine(dir.FullName, "engine", "uxplay.exe");
        }

        // 3. Installation MSYS2 standard (voir scripts/build-engine.sh).
        yield return @"C:\msys64\ucrt64\bin\uxplay.exe";
        yield return @"C:\msys64\mingw64\bin\uxplay.exe";

        // 4. PATH.
        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var part in path.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            yield return Path.Combine(part.Trim(), "uxplay.exe");
        }
    }

    /// <summary>
    /// Dossier contenant les DLL GStreamer/OpenSSL dont uxplay.exe a besoin.
    /// UxPlay compilé sous MSYS2 les charge depuis C:\msys64\ucrt64\bin.
    /// </summary>
    public static string GStreamerBinDirectory(string enginePath)
    {
        var engineDir = Path.GetDirectoryName(enginePath) ?? "";

        if (HasGStreamer(engineDir))
        {
            return engineDir;
        }

        const string msys = @"C:\msys64\ucrt64\bin";
        if (HasGStreamer(msys))
        {
            return msys;
        }

        return engineDir;
    }

    /// <summary>
    /// Décodeur H.264 à demander au moteur. UxPlay utilise <c>decodebin</c> par
    /// défaut, qui choisit <c>d3d12h264dec</c> (rang 258) — déconseillé par la
    /// documentation d'UxPlay sur certaines cartes NVIDIA. On force le chemin
    /// DXVA stable <c>d3d11h264dec</c> quand son plugin est présent : mesuré à
    /// ~2 ms par image en 1080p, contre ~87 ms en décodage logiciel.
    /// </summary>
    public static string PreferredDecoder(string binDirectory)
    {
        try
        {
            return Directory.Exists(binDirectory) &&
                   Directory.EnumerateFiles(binDirectory, "libgstd3d11*.dll").Any()
                ? "d3d11h264dec"
                : "decodebin";
        }
        catch
        {
            return "decodebin";
        }
    }

    /// <summary>Vrai si le dossier contient les DLL GStreamer (nom MinGW : libgstreamer-*).</summary>
    public static bool HasGStreamer(string directory)
    {
        try
        {
            return Directory.Exists(directory) &&
                   Directory.EnumerateFiles(directory, "*gstreamer-1.0-0.dll").Any();
        }
        catch
        {
            return false;
        }
    }
}
