using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using AirMirror.Services;

namespace AirMirror;

/// <summary>
/// Diagnostic exécuté avec "AirMirror.exe --selftest" : vérifie le moteur,
/// le périphérique audio et la couche Win32 sans ouvrir de fenêtre.
/// </summary>
internal static class SelfTest
{
    [DllImport("kernel32.dll")]
    private static extern bool AttachConsole(int processId);

    public static int Run()
    {
        AttachConsole(-1);

        var report = new StringBuilder();
        var failures = 0;

        void Check(string name, bool ok, string detail = "")
        {
            if (!ok)
            {
                failures++;
            }

            var line = $"[{(ok ? "OK  " : "ECHEC")}] {name}{(detail.Length > 0 ? " — " + detail : "")}";
            report.AppendLine(line);
            Console.WriteLine(line);
        }

        // 1. Paramètres : aller-retour JSON.
        var temp = Path.Combine(Path.GetTempPath(), $"airmirror-selftest-{Guid.NewGuid():N}.json");
        var settings = new AppSettings { DeviceName = "Test-PC", Port = 47100 };
        settings.Save(temp);
        var reloaded = AppSettings.Load(temp);
        Check("Paramètres persistés", reloaded.DeviceName == "Test-PC" && reloaded.Port == 47100);
        File.Delete(temp);

        var args = reloaded.BuildEngineArguments("d3d11h264dec");
        Check("Arguments moteur", args.Contains("-vsync") && args.Contains("-p") && args.Contains("-vd"),
            string.Join(' ', args));

        // 1b. Profils de qualité vidéo.
        var fluid = QualityProfile.ById("fluid");
        var eco = QualityProfile.ById("eco");
        Check("Profils de qualité vidéo", QualityProfile.All.Length >= 4 &&
                                          fluid is { Fps: 60, Resolution: "1920x1080" } &&
                                          eco is { Fps: 30, Resolution: "1280x720" },
            string.Join(", ", Array.ConvertAll(QualityProfile.All, p => p.Short)));

        var profileArgs = new AppSettings { Quality = "minimal" }.BuildEngineArguments();
        var fpsIndex = profileArgs.IndexOf("-fps");
        var resIndex = profileArgs.IndexOf("-s");
        Check("Profil appliqué aux arguments",
            fpsIndex >= 0 && profileArgs[fpsIndex + 1] == "60" &&
            resIndex >= 0 && profileArgs[resIndex + 1] == "1280x720",
            "minimal → 1280x720 @ 60 i/s");

        // 1c. Mesure de latence réseau (vers l'iPhone connecté, sinon la passerelle).
        var sample = QualityProbe.MeasureAsync(settings.Port).GetAwaiter().GetResult();
        Check("Mesure de latence réseau", sample is not null,
            sample is null
                ? "aucune cible joignable"
                : $"{sample.Peer} : moy {sample.AvgMs:0} ms, gigue {sample.JitterMs:0.0} ms, " +
                  $"perte {sample.LossPercent:0} %, lien {sample.LinkMbps:0} Mbit/s → " +
                  QualityProfile.ById(QualityProfile.Recommend(sample)).Short);

        // 2. Moteur AirPlay.
        var enginePath = EngineLocator.Find(settings.EnginePath);
        Check("Moteur uxplay.exe trouvé", enginePath is not null, enginePath ?? "absent");

        if (enginePath is not null)
        {
            var gst = EngineLocator.GStreamerBinDirectory(enginePath);
            Check("DLL GStreamer disponibles", EngineLocator.HasGStreamer(gst), gst);
        }

        // 3. Sortie audio (Core Audio).
        var audio = new AudioOutput();
        Check("Périphérique audio par défaut", audio.IsAvailable);

        if (audio.IsAvailable)
        {
            var volume = audio.Volume;
            audio.Volume = volume;
            var muted = audio.Muted;
            audio.Muted = muted;
            Check("Lecture/écriture du volume", true,
                $"{Math.Round(volume * 100)} %{(muted ? ", muet" : "")}");
        }

        // 5. Contrôle des sockets du moteur (le mDNS manquant est un échec silencieux).
        var (portsOk, portsText) = PortCheck.Describe(0, settings.Port);
        Check("Contrôle des ports du moteur",
            portsText.Contains("47101") && portsText.Contains("5353"),
            portsText + (portsOk ? "" : " (aucun moteur en cours : attendu hors réception)"));

        // 5b. Le contrôle doit distinguer les processus : sinon il annoncerait le
        // port d'un autre logiciel comme celui du moteur (cas du mDNS partagé).
        var probe = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        probe.Start();
        var probePort = ((System.Net.IPEndPoint)probe.LocalEndpoint).Port;
        var own = PortCheck.TcpListening(Environment.ProcessId, probePort);
        var foreign = PortCheck.TcpListening(Environment.ProcessId + 1, probePort);
        probe.Stop();
        Check("Contrôle des ports par processus", own && !foreign,
            $"port {probePort} : vu pour ce processus, pas pour un autre");

        // 4. Couche Win32.
        var windows = MirrorWindow.CountVisibleTopLevel();
        Check("Énumération des fenêtres", windows > 0, $"{windows} fenêtres visibles");

        var logPath = Path.Combine(AppContext.BaseDirectory, "selftest.log");
        try
        {
            File.WriteAllText(logPath, report.ToString(), Encoding.UTF8);
            Console.WriteLine($"Rapport : {logPath}");
        }
        catch
        {
            // Rapport non critique.
        }

        Console.WriteLine(failures == 0 ? "RESULTAT : OK" : $"RESULTAT : {failures} échec(s)");
        return failures;
    }
}
