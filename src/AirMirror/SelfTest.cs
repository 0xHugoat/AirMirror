using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using AirMirror.Services;

namespace AirMirror;

/// <summary>
/// Diagnostic run with "AirMirror.exe --selftest": checks the engine, the audio
/// device and the Win32 layer without opening a window.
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

            var line = $"[{(ok ? "OK  " : "FAIL")}] {name}{(detail.Length > 0 ? " — " + detail : "")}";
            report.AppendLine(line);
            Console.WriteLine(line);
        }

        // 1. Settings: JSON round-trip.
        var temp = Path.Combine(Path.GetTempPath(), $"airmirror-selftest-{Guid.NewGuid():N}.json");
        var settings = new AppSettings { DeviceName = "Test-PC", Port = 47100 };
        settings.Save(temp);
        var reloaded = AppSettings.Load(temp);
        Check("Settings persisted", reloaded.DeviceName == "Test-PC" && reloaded.Port == 47100);
        File.Delete(temp);

        var args = reloaded.BuildEngineArguments("d3d11h264dec");
        Check("Engine arguments", args.Contains("-vsync") && args.Contains("-p") && args.Contains("-vd"),
            string.Join(' ', args));

        // 1b. Video quality profiles.
        var fluid = QualityProfile.ById("fluid");
        var eco = QualityProfile.ById("eco");
        Check("Video quality profiles", QualityProfile.All.Length >= 4 &&
                                          fluid is { Fps: 60, Resolution: "1920x1080" } &&
                                          eco is { Fps: 30, Resolution: "1280x720" },
            string.Join(", ", Array.ConvertAll(QualityProfile.All, p => p.Short)));

        var profileArgs = new AppSettings { Quality = "minimal" }.BuildEngineArguments();
        var fpsIndex = profileArgs.IndexOf("-fps");
        var resIndex = profileArgs.IndexOf("-s");
        Check("Profile applied to arguments",
            fpsIndex >= 0 && profileArgs[fpsIndex + 1] == "60" &&
            resIndex >= 0 && profileArgs[resIndex + 1] == "1280x720",
            "minimal → 1280x720 @ 60 fps");

        // 1d. Engine log parsing: the shape of the device and the recording state are
        // read from lines UxPlay prints at INFO level.
        // 498x1080 is what a real iPhone sent (seen in the log of the first working session);
        // 1640x2360 is an iPad 10.9" in portrait. They must give 9:19.5 and 3:4.
        var phoneOk = EngineLog.TryParseGeometry(
            "*** codec is h264: geometry is (w,h)=(498,1080) (source); (x,y)=(0,0); (w,h)=(498,1080)",
            out var phoneWidth, out var phoneHeight);
        var padOk = EngineLog.TryParseGeometry(
            "*** codec is h264: geometry is (w,h)=(1640,2360) (source); (x,y)=(0,0); (w,h)=(1640,2360)",
            out var padWidth, out var padHeight);
        Check("Device geometry parsed", phoneOk && padOk &&
                                         phoneHeight == 1080 && padWidth == 1640 &&
                                         phoneWidth / (double)phoneHeight is > 0.45 and < 0.47 &&
                                         padWidth / (double)padHeight is > 0.69 and < 0.70,
            $"iPhone {phoneWidth}x{phoneHeight} → {phoneWidth / (double)phoneHeight:0.###}:1, " +
            $"iPad {padWidth}x{padHeight} → {padWidth / (double)padHeight:0.###}:1");

        // The stream statistics arrive as a plist, ~40 XML lines per second: they must be
        // swallowed and replaced by one readable line.
        var stats = new EngineLog.StreamStatsParser();
        var eaten = 0;
        string? digest = null;
        foreach (var line in new[]
                 {
                     "\t<key>submitSurfaceFPS</key>", "\t<integer>60</integer>",
                     "\t<key>encoderDropFPS</key>", "\t<integer>2</integer>",
                     "\t<key>rttAvg</key>", "\t<integer>19</integer>",
                     "\t</dict>", "\t</plist>"
                 })
        {
            if (stats.Feed(line, out var line6))
            {
                eaten++;
                digest ??= line6;
            }
        }

        Check("Stream stats filtered", eaten == 8 && digest is not null &&
                                       digest.Contains("60 fps sent") &&
                                       digest.Contains("2 dropped") &&
                                       digest.Contains("RTT 19 ms"),
            digest ?? "no summary produced");

        // 1e. A black frame must be rejected before it is saved as a "screenshot".
        var probeBitmap = new System.Windows.Media.Imaging.WriteableBitmap(
            8, 8, 96, 96, System.Windows.Media.PixelFormats.Bgra32, null);
        var pixels = new byte[8 * 8 * 4];
        probeBitmap.WritePixels(new System.Windows.Int32Rect(0, 0, 8, 8), pixels, 8 * 4, 0);
        var blackRejected = ScreenCapture.IsBlank(probeBitmap);
        Array.Fill(pixels, (byte)120);
        probeBitmap.WritePixels(new System.Windows.Int32Rect(0, 0, 8, 8), pixels, 8 * 4, 0);
        Check("Blank capture detection", blackRejected && !ScreenCapture.IsBlank(probeBitmap),
            "all-black frame rejected, uniform grey kept");

        // 1c. Network latency measurement (to the connected iPhone, otherwise the gateway).
        var sample = QualityProbe.MeasureAsync(settings.Port).GetAwaiter().GetResult();
        Check("Network latency measurement", sample is not null,
            sample is null
                ? "no reachable target"
                : $"{sample.Peer}: avg {sample.AvgMs:0} ms, jitter {sample.JitterMs:0.0} ms, " +
                  $"loss {sample.LossPercent:0} %, link {sample.LinkMbps:0} Mbit/s → " +
                  QualityProfile.ById(QualityProfile.Recommend(sample)).Short);

        // 2. AirPlay engine.
        var enginePath = EngineLocator.Find(settings.EnginePath);
        Check("uxplay.exe engine found", enginePath is not null, enginePath ?? "missing");

        if (enginePath is not null)
        {
            var gst = EngineLocator.GStreamerBinDirectory(enginePath);
            Check("GStreamer DLLs available", EngineLocator.HasGStreamer(gst), gst);
        }

        // 3. Audio output (Core Audio).
        var audio = new AudioOutput();
        Check("Default audio device", audio.IsAvailable);

        if (audio.IsAvailable)
        {
            var volume = audio.Volume;
            audio.Volume = volume;
            var muted = audio.Muted;
            audio.Muted = muted;
            Check("Volume read/write", true,
                $"{Math.Round(volume * 100)} %{(muted ? ", muted" : "")}");
        }

        // 5. Engine socket check (missing mDNS is a silent failure).
        var (portsOk, portsText) = PortCheck.Describe(0, settings.Port);
        Check("Engine port check",
            portsText.Contains("47101") && portsText.Contains("5353"),
            portsText + (portsOk ? "" : " (no engine running: expected when not receiving)"));

        // 5b. The check must tell processes apart: otherwise it would report
        // another program's port as the engine's (the shared mDNS case).
        var probe = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        probe.Start();
        var probePort = ((System.Net.IPEndPoint)probe.LocalEndpoint).Port;
        var own = PortCheck.TcpListening(Environment.ProcessId, probePort);
        var foreign = PortCheck.TcpListening(Environment.ProcessId + 1, probePort);
        probe.Stop();
        Check("Per-process port check", own && !foreign,
            $"port {probePort}: seen for this process, not for another");

        // 6. Package context: an MSIX build declares its firewall rules itself, an
        // installed one does not. Both are valid, so this line never fails.
        var packaged = AppPackage.IsPackaged;
        Check("Package context", true,
            packaged ? "running from an MSIX package (firewall rules from the manifest)"
                     : "unpackaged (MSI or portable build)");

        // 4. Win32 layer.
        var windows = MirrorWindow.CountVisibleTopLevel();
        Check("Window enumeration", windows > 0, $"{windows} visible windows");

        var logPath = Path.Combine(AppContext.BaseDirectory, "selftest.log");
        try
        {
            File.WriteAllText(logPath, report.ToString(), Encoding.UTF8);
            Console.WriteLine($"Report: {logPath}");
        }
        catch
        {
            // The report is not critical.
        }

        Console.WriteLine(failures == 0 ? "RESULT: OK" : $"RESULT: {failures} failure(s)");
        return failures;
    }
}
