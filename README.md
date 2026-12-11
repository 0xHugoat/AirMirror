# AirMirror — AirPlay receiver for Windows

Turns a Windows PC into an AirPlay receiver: the iPhone screen appears **in an
iPhone-shaped window** (not full screen), with the sound on the PC's speakers or headset.

How to use it: iPhone → Control Center → **Screen Mirroring** → pick the PC.
No app to install on the iPhone. No control of the iPhone from the PC.

_French version: [README.fr.md](README.fr.md)._

---

## 1. Architecture decision (and why)

### What AirPlay actually requires

AirPlay screen mirroring is not a plain RTSP + H.264 stream:

| Brick | Role | Difficulty |
|---|---|---|
| mDNS/DNS-SD (`_airplay._tcp`, `_raop._tcp`) | make the PC show up in the iPhone list | doable |
| `/info`, `SETUP`, `RECORD`, `/stream` | session negotiation | doable (binary plists) |
| **FairPlay (fp-setup + SAP)** | AES session key exchange | **keys come from reverse engineering** |
| AES-CTR encrypted H.264 | the video itself | needs those keys |
| AAC + NTP | audio + lip sync | doable |

FairPlay is the blocker: without the session keys the received video cannot be decrypted.
Those keys are not public; they come from the `playfair` library (reverse engineered),
used by every free receiver (RPiPlay, UxPlay, shairport-sync, airplay2-receiver).
Rewriting that part "cleanly" is not possible without an Apple partnership.

### Chosen design

```
┌──────────────────────────────┐
│ AirMirror (WPF / .NET)       │  UI, volume, mirror window, firewall
│  MainWindow / Services       │
└──────────────┬───────────────┘
               │ child process (arguments + logs)
┌──────────────▼───────────────┐
│ uxplay.exe  (AirPlay engine) │  mDNS, FairPlay, H.264/AAC, GStreamer
│  GStreamer : d3d11videosink  │  → native video window (the one we resize)
│              wasapisink      │  → Windows default audio device
└──────────────────────────────┘
```

* **Engine**: [UxPlay](https://github.com/FDH2/UxPlay) (GPLv3), the only maintained
  AirPlay *mirroring* implementation that works with recent iOS. Built from `master`
  (1.74+) because that branch ships its own mDNS responder: **no need to install Apple's
  Bonjour SDK**.
* **Application**: WPF/.NET, zero NuGet dependencies, adding what the engine does not do:
  a modern UI, volume control, the "iPhone" window shape, full screen on demand,
  disconnect, firewall rule, connection status.

### What the protocol does not allow (and is therefore assumed)

AirPlay is **one-way**: the iPhone sends picture + sound, the receiver cannot drive the
phone (no mouse, no keyboard, no content change). The requests "do not control the iPhone /
install nothing on the iPhone" are therefore respected by nature — that is not a
limitation of this app but of the protocol.

---

## 2. Licensing and Apple restrictions — read before distributing anything

**AirMirror itself is licensed under the GNU General Public License v3** — full text in
[LICENSE](LICENSE). It ships the UxPlay engine, which is GPLv3, so the package as a whole
must stay GPLv3: every binary distribution has to come with the sources of this repository
*and* of the engine, and cannot be relicensed under other terms.

* **AirPlay is not a public protocol.** Apple publishes no reception specification;
  official receivers (AirServer, Reflector, TVs, speakers) go through the **MFi** program,
  with an authentication chip and the **MFi-SAP** key exchange (AES-128, ECDH Curve25519,
  RSA signature by the chip).
  Source: [Apple — Verifying accessories](https://support.apple.com/guide/security/verifying-accessories-sec70a4f377d/web).
* **UxPlay is GPLv3.** The engine uses `playfair`, a GPL library whose own README says:
  *"The legal status of that library is unclear"*.
* **Practical consequence**:
  * **personal / experimental** use: that is the scope of this project;
  * **redistributing** the app with the engine ⇒ the whole must stay GPLv3, sources
    included (copyleft), and the risk tied to the FairPlay constants (Apple copyright /
    DMCA §1201) remains;
  * **commercial product** ⇒ get an MFi licence or a licensed reception SDK (AirServer,
    etc.). This project is not a substitute for an Apple licence.

Nothing in this repository bypasses a content DRM: protected videos (Apple TV, Netflix…)
show up black, as on any uncertified receiver.

---

## 3. Installation

### Requirements

* Windows 10/11 64-bit.
* iPhone and PC on **the same Wi-Fi network** (the Windows network profile should be
  "Private").
* Nothing else: the package brings the .NET runtime, the AirPlay engine, GStreamer and the
  plugins it needs. No MSYS2, no .NET install, no developer mode.

### a) Install the release (recommended)

Download `AirMirror-Setup.msi` from the Releases page and **double-click it**:

1. *Next* → accept the license → *Install* → *Finish*.
2. Nothing is asked: the MSI installs **per user** (no administrator prompt, no UAC) into
   `%LOCALAPPDATA%\AirMirror`.
3. It creates a **Start menu** shortcut and a **desktop** shortcut, both named *AirMirror*.
4. On the first launch, click **"Allow through Windows Firewall"** once (see §3 d). This is
   the only action left, and it does ask for UAC, because firewall rules are machine-wide.

Measured on a standard user account (no administrator rights):
`msiexec /i AirMirror-Setup.msi /qn` returns 0, the files land in
`%LOCALAPPDATA%\AirMirror` (engine included: 143 DLLs, 43 plugins), and both shortcuts are
created. Uninstall removes the folder, both shortcuts and the registry entries, and keeps
`%APPDATA%\AirMirror`. One nuance: the uninstall entry is registered machine-wide
(`HKLM\...\Uninstall`), so removing the app from *Settings* can ask for elevation even
though the installation itself did not.

To remove it: *Settings → Apps → Installed apps → AirMirror → Uninstall* (or
`msiexec /x AirMirror-Setup.msi`). The shortcuts and the program folder go away; the settings
in `%APPDATA%\AirMirror` are kept on purpose so a reinstall finds your quality profile again.

### b) Build the AirPlay engine (only when building from source)

Requires the .NET SDK 8+ (tested with .NET 11) for the app itself.

1. Install MSYS2: `winget install MSYS2.MSYS2` (default path `C:\msys64`).
2. Open an **MSYS2 UCRT64** terminal and run, from the repository root:

   ```bash
   bash scripts/build-engine.sh
   bash scripts/bundle-engine.sh
   ```

   The very first run may close the terminal (update of `msys2-runtime`): **run the script
   again**. At the end, `engine\` holds `uxplay.exe`, the 143 DLLs and the 43 GStreamer
   plugins the app needs — that folder is what makes the install self-sufficient, so it is
   git-ignored (188 MB) and only ships in the Release assets.

### c) Run or package the application

```bash
dotnet run --project src/AirMirror/AirMirror.csproj
```

or the published build:

```bash
# Self-contained exe (nothing to install on the target machine)
dotnet publish src/AirMirror/AirMirror.csproj -c Release -r win-x64 --self-contained true -o dist

# The engine folder must ship next to the exe: the app looks for it in dist\engine\.
cp -r engine dist/engine

# Optional portable archive, if a no-installer download is wanted (dist/ is git-ignored)
# Use the bsdtar shipped with Windows 10/11. Compress-Archive (and .NET's
# CreateFromDirectory under PowerShell 5.1) stores 'engine\uxplay.exe' with backslashes,
# which is not valid in a zip and breaks extraction outside Windows.
"C:\Windows\System32\tar.exe" -a -c -f dist-AirMirror-win-x64.zip -C dist .

# Installer for a GitHub Release (WiX v5 as a dotnet tool, no admin)
dotnet tool install --global wix --version 5.*
wix extension add WixToolset.UI.wixext/5.0.2
# Name the output exactly like the release asset: the README and the uninstall
# command both expect AirMirror-Setup.msi
wix build installer/AirMirror.wxs -o AirMirror-Setup.msi -arch x64 -ext WixToolset.UI.wixext
```

Do not use `-p:PublishSingleFile=true`: WPF published as a single file fails at startup
(`BadImageFormatException` on `DirectWriteForwarder.dll`). Current sizes: `dist\` ~326 MB
(453 files, ~325 MB once installed), MSI ~114 MB.

### c-2) Package for the Microsoft Store (MSIX)

The MSI above stays the way to ship on GitHub, but an unsigned installer is exactly what
makes Windows show *"Windows protected your PC"*. A Store submission removes that: the
Store re-signs the package with a Microsoft certificate, so it carries full reputation and
installs per user without elevation.

```bash
# 1. Same build as §3 c: published app in dist\, bundled engine in engine\.
dotnet publish src/AirMirror/AirMirror.csproj -c Release -r win-x64 --self-contained true -o dist

# 2. Pack: the identity values come from Partner Center → Product identity.
pwsh -File scripts/build-msix.ps1 -Version 1.2.0 `
     -IdentityName 'AirMirror.AirPlay' `
     -Publisher 'CN=00000000-0000-0000-0000-000000000000' `
     -PublisherDisplayName 'Your Name'

# → dist-AirMirror.msix, uploaded in Partner Center → Packages.
```

* `makeappx.exe` (and `signtool.exe`) come from the Windows SDK:
  `winget install Microsoft.WindowsSDK.10.0.26100`. Without administrator rights the
  same tools come from the NuGet package `Microsoft.Windows.SDK.BuildTools`: extract it
  into `build\sdk\tools` and the script finds them there (measured with the bundled
  engine: 187 MB on disk, `.msix` 135 MB, against a 114 MB MSI).
* The `.msix` does **not** have to be signed for a Store submission: the Store replaces
  any signature with its own, so the default output is unsigned. `-DevCertificate`
  creates a self-signed certificate for a local `Add-AppxPackage` test, `-Thumbprint`
  signs with an existing certificate.
* `Identity/Name`, `Identity/Publisher` and `Properties/PublisherDisplayName` must match
  Partner Center **byte for byte** (Publisher is a `CN=<guid>`, not a company name), and
  the display name must be a reserved name, otherwise the upload is rejected.
* The manifest is `installer/msix/AppxManifest.xml`; the script fills its tokens
  (`@VERSION@`, `@PUBLISHER@`, …) and generates the four tile images.
* Do **not** attach the unsigned `.msix` to a GitHub release: without a signature nobody
  can install it (Windows returns `0x800B0109`). It is the artifact to upload in Partner
  Center, where the Store re-signs it.

The video pipeline is untouched — same exe, same engine, same `d3d11h264dec`, same medium
integrity level, no sandbox. Only the packaging and three behaviours change:

| Behavior | MSI | MSIX |
|---|---|---|
| Firewall | button + UAC, rule created through PowerShell | rules declared in the manifest (TCP 47100-47102, UDP 5353, all profiles), applied at install with no prompt; the in-app button is hidden |
| Settings | `%APPDATA%\AirMirror\settings.json`, kept after uninstall | redirected to `%LOCALAPPDATA%\Packages\<identity>\LocalCache\Roaming\AirMirror\settings.json`, removed with the package |
| Elevation | possible | impossible by design: a packaged process cannot `runas` |

Two caveats before investing in certification:

* Store policy forbids apps that circumvent technical protection measures; this receiver
  decrypts FairPlay through `playfair`, whose legal status this README itself calls
  unclear (§2). Certification can reject the submission on that basis.
* This MSIX path was **written but not executed** on the machine that added it (no .NET
  SDK, no Windows SDK, no `engine\`). The script's staging, tile and manifest steps were
  run and checked, but `makeappx`/`signtool` were never invoked and the package was never
  installed: run the commands above on a machine with both SDKs before relying on it.

### d) Allow it through the firewall

In the app: **"Allow through Windows Firewall"** button (asks for UAC) — creates an inbound
rule for `uxplay.exe` on **all profiles** (`Any`). That is deliberate: Windows very often
classifies a home Wi-Fi as "Public", and a rule limited to the Private profile would then
have no effect. Without that rule, the iPhone will not see the PC.

### e) First connection, step by step

1. **One receiver at a time.** Close any leftover `uxplay.exe` (another PC started by hand,
   an old instance): two engines with the same MAC address fight over the mDNS
   announcement and can block discovery.
2. **Start the app** and read the first lines of the log:

      ```
   Engine started: …\engine\uxplay.exe (name "Mon-PC", ports 47100-47102, 1920x1080 @ 60 fps, decoder d3d11h264dec)
   Network check: TCP 47101 ✓ • mDNS (UDP 5353) ✓
   ```

   The `Engine started` line gives the **actual frame rate** requested from the iPhone: if
   it says `30 fps`, the active profile is "Balanced" (or "Eco") — pick "Fluid" for 60 fps.
   The `Network check` line is the key point: with `mDNS (UDP 5353) ✗`, the PC is **not**
   discoverable, even if everything else runs.
3. **App status**: "Ready — waiting for the iPhone" (indicator lit).
4. **Same network**: iPhone and PC on the same Wi-Fi, without client isolation (the box's
   "AP isolation" / "guest network" option turned off).
5. **iPhone**: Control Center → **Screen Mirroring** → the PC name (the machine name by
   default, editable in the app).
6. **What should appear when it works**: `raop_rtp_mirror starting mirroring` (the iPhone
   is streaming), then `Client connected: mirror window found.` and
   `iPhone-shaped mirror window (…)` — the 9:19.5 window opens in the middle of the screen.

#### Reading the log

The log mixes lines from the app (English) and from the UxPlay engine (its own wording).

| Log line | Meaning / action |
|---|---|
| `mDNS unavailable (port 5353 already taken by …): restarting the engine (1/2)` | the app saw the engine did not get the mDNS port and restarts it (2 attempts). If both fail, close the software named on the line (browser/editor with mDNS, Apple tools) and restart reception |
| `Network check: … mDNS (UDP 5353) ✗` | the engine runs without mDNS: the PC is invisible to the iPhone. Check with `netstat -ano \| findstr 5353` that 5353 is listed for the engine PID |
| `Network check: TCP 47101 ✗` | the engine is not listening: port taken or engine stuck — restart the app |
| `raop_rtp_mirror starting mirroring` | the iPhone is streaming: everything is correct on the receiving side |
| `raop_rtp_mirror tcp socket was closed by client` | the iPhone disconnected (lock, network loss) — normal, a new connection is enough |
| `409 Conflict: Server is connected to another client` / `rejecting new connection request from …` | another device is already connected: "Disconnect" button, then retry |
| `Client Authentication Failure (client proof not validated)` | FairPlay pairing refused: restart reception and retry from the iPhone |
| `ignoring AirPlay video streaming request (use option -hls …)` | HLS video request (TV/video apps), unrelated to screen mirroring |
| `The videosink "…" failed, retrying with autovideosink` | the sink/decoder does not exist in this GStreamer; the DXVA settings come back on the next start |
| `The engine stopped.` | engine killed or crashed; "Start receiving" |
| no line after `Initialized server socket(s)` | exactly the case flagged by `Network check … ✗` |

### f) On another PC: unsigned exe, SmartScreen, antivirus

The exe is **not signed** (a code-signing certificate costs ~$300/year). There is nothing
to disable on most PCs, but here is what may require an action:

| Situation | What is displayed | What to do |
|---|---|---|
| Download through a browser (SmartScreen) | "Windows protected your PC" | *More info* → *Run anyway* |
| File flagged as coming from the Internet | — | `Unblock-File .\AirMirror.exe` (PowerShell) or Properties → *Unblock* |
| **Smart App Control** enabled (recent Windows 11) | "This app can't run" | there is no "run anyway" button: Smart App Control has to be turned off (Settings → Privacy & security → Windows Security → App & browser control). It is **permanent**: it cannot be re-enabled without reinstalling Windows. Current state: `reg query "HKLM\SYSTEM\CurrentControlSet\Control\CI\Policy" /v VerifiedAndReputablePolicyState` (0 = off, 1 = on) |
| Firewall rule to create | UAC | elevation asked by the "Allow through Windows Firewall" button, or *Allow access* on the Windows prompt at first launch |
| Defender / third-party antivirus | possible false positive (unsigned, 326 MB install) | add an exclusion, or rebuild from source (§3 b + §3 c) |

Nothing else is needed: no developer mode, no Windows feature to add (neither "File
receiving" nor Miracast), and neither .NET nor GStreamer has to be installed — everything
ships with the package. On the development PC, Smart App Control is 0: no setting to touch.

---

## 4. Features

| Request | Implementation |
|---|---|
| AirPlay reception from an iPhone | UxPlay engine (AirPlay 2 mirror) |
| Real-time 1080p video | `-s 1920x1080 -fps 60`, H.264 hardware decoding forced to DXVA (`-vd d3d11h264dec`) |
| Real-time sound | `-as wasapisink` → default speakers/headset |
| Wi-Fi-appropriate smoothness | quality profiles (automatic or manual) driving frame rate + resolution, see §4.1 |
| Latency measurement | "Measure" button: RTT, jitter, loss and link rate, with a recommended profile |
| Low latency | frame timed by timestamp by default; "Minimum latency" checkbox = `-vsync no` |
| Automatic detection | UxPlay's built-in mDNS + fixed ports + firewall rule |
| Disconnect button | ends the session (engine restart, the iPhone goes back to "not connected") |
| Full screen | dedicated button (Win32 `WS_POPUP` on the current monitor), **never by default** |
| Volume | Core Audio API (`IAudioEndpointVolume`) on the default output device: 1 % per wheel notch, 0.5 % with Shift, sub-percent values kept (no rounding) |
| Window shaped like the device | native window whose **client area** (where the video shows) matches the **frame the device sends** — measured: iPhone `498x1080` (9:19.5), iPad 3:4 — ~85 % of screen height, centered, movable; the shape is **reapplied** if GStreamer resizes its window (first frame, rotation) |
| iPad support | no fixed ratio any more: the window follows the stream geometry, so a 4:3 iPad fills it instead of sitting in a 9:19.5 frame |
| Screenshot | button capturing the mirror window to `Pictures\AirMirror\AirMirror-<date>.png` |
| Modern UI | WPF, dark theme, no external dependency |
| No control of the iPhone | not supported by the protocol, so absent by construction |

### 4.1 Smoothness: frame rate, resolution and latency measurement

AirPlay only sends what the receiver asks for: `-fps` and `-s` set the maximum frame rate
and resolution, hence the H.264 bitrate. Too high for the Wi-Fi → dropped frames and
stutter; too low → soft picture.

Available profiles ("VIDEO QUALITY" list):

| Profile | Setting | Use |
|---|---|---|
| Automatic | chosen by the network measurement | default after selection |
| Fluid | 1920x1080 @ 60 fps | Wi-Fi 5/6 close to the box (measured here: 865 Mbit/s, 1 ms) |
| Responsive | 1280x720 @ 60 fps | average link, keeps motion smooth |
| Balanced | 1920x1080 @ 30 fps | average link, keeps still detail |
| Eco | 1280x720 @ 30 fps | weak Wi-Fi, losses or high jitter |

The measurement ("Measure") sends 8 pings to the iPhone when a session is open (address
read from the engine's TCP table), otherwise to the gateway, and reads the negotiated rate
of the Wi-Fi interface. Automatic choice rule:

* loss ≥ 3 %, jitter ≥ 30 ms, RTT ≥ 80 ms or link < 40 Mbit/s → **Eco**;
* loss > 0, jitter ≥ 18 ms, RTT ≥ 40 ms or link < 200 Mbit/s → **Responsive**;
* jitter ≥ 10 ms, RTT ≥ 20 ms or link < 450 Mbit/s → **Balanced**;
* otherwise → **Fluid**.

UxPlay does not change these values at runtime: a profile change restarts the engine. If
the iPhone is mirroring, the new profile is announced and applied on the next connection
("Disconnect" button, then "Screen Mirroring").

In automatic mode the receiver now starts first and the link is measured during startup,
so the PC is discoverable at once: the measurement only refines the profile for the next
connection (measured: engine started after 1.5 s, against 3.6 s when the probe ran first).

Decoding: `decodebin` (UxPlay's default) picks `d3d12h264dec` (rank 258), which UxPlay's
docs advise against on some NVIDIA cards. The app forces `d3d11h264dec` (rank 257, DXVA)
when the `libgstd3d11.dll` plugin is present, and falls back to `decodebin` on failure.

### 4.2 Device shape (iPhone and iPad)

The engine prints the size of the stream it receives:

```
*** codec is h264: geometry is (w,h)=(498,1080) (source); (x,y)=(0,0); (w,h)=(498,1080)
```

That line is parsed (`EngineLog.TryParseGeometry`) and the mirror window is shaped from it:
**0.4611 = 9/19.5** for an iPhone (the value above is from a real session, not a guess),
3:4 for an iPad in portrait, 4:3 in landscape. Resizing the
window is pointless without it, because the window is ours — only the engine knows what
the client really sends. A new geometry (rotation, or another device) reshapes the window
once, without fighting a window the user maximized.

### 4.3 Screenshot

**Screenshot** grabs the client area of the mirror window. The picture is drawn by a
D3D11 flip-model surface, so `BitBlt` alone returns black: `PrintWindow` with
`PW_RENDERFULLCONTENT` is tried first, and if the result is blank the code raises the
window and blits the visible screen region instead. A frame that is still uniform (all
black or all white) is rejected rather than saved. Files go to
`%USERPROFILE%\Pictures\AirMirror\AirMirror-YYYY-MM-DD_HH-mm-ss.png`.

Measured on a real session: a 387x838 client area produced a 385 KB PNG at the exact
client size.

#### Recording: implemented, measured, removed

UxPlay 1.74 accepts `-mp4 <base>`, so recording was implemented and tested against a real
iPhone session. It does **not** work with this engine build:

* UxPlay pastes the file name into a GStreamer launch string
  (`… ! filesink location=<value>`), where a backslash escapes the next character. A plain
  `C:\Users\…` path therefore reached the sink as `Userscont…`, and the file was created
  in the engine folder (measured: a 0-byte
  `UserscontaVideosAirMirrorAirMirror-<date>.1.H264.AAC.mp4`). Forward slashes fix that.
* With the path fixed, the file appears in `Videos\AirMirror` but stays **0 byte**, during
  the stream *and* after the device stopped mirroring. Tested twice, on a 60 fps session;
  `mp4mux` logs `Started recording to:` and then writes nothing.

A button that silently writes empty files is worse than no button, so the feature was
removed instead of shipped. Re-adding it needs a `GST_DEBUG=qtmux:6` session with a device
attached, to find why the muxer never writes. No GIF either: the bundled GStreamer has no
`gifenc` plugin.

## 5. Advanced settings

`%APPDATA%\AirMirror\settings.json`:

```json
{
  "DeviceName": "Mon-PC",
  "Port": 47100,
  "EnginePath": "",
  "VideoSink": "d3d11videosink force-aspect-ratio=true",
  "AudioSink": "wasapisink",
  "Resolution": "1920x1080",
  "Fps": 60,
  "Quality": "",
  "AutoProfile": "fluid",
  "VideoDecoder": "",
  "LowLatency": false,
  "KeepMirrorOnTop": false,
  "FitIPhoneWindow": true
}
```

* `Quality`: `"auto"` (network measurement), `"fluid"`, `"minimal"`, `"balanced"`,
  `"eco"`, or empty to use `Resolution`/`Fps` as-is.
* `AutoProfile`: last profile chosen by the automatic measurement.
* `VideoDecoder`: empty = `d3d11h264dec` if available, otherwise `decodebin`; force
  `"avdec_h264"` for software decoding (only useful with a broken driver).
* `LowLatency`: `true` = `-vsync no` (minimum latency, network jitter is no longer
  smoothed); `false` = frame timed by timestamp, smoother.
* `EnginePath`: explicit path to `uxplay.exe` (otherwise automatic search: `engine\`,
  `C:\msys64\ucrt64\bin`, `PATH`).
* `AudioSink`: to send sound to a device **other** than the default one, use
  `"wasapisink device=\"{guid}\""` (GUID given by `gst-device-monitor-1.0 Audio`).
* `VideoSink`: `d3d11videosink force-aspect-ratio=true` (recommended: picture never
  distorted); the app falls back to `autovideosink` if the sink or the option is missing.
* `Port`: 3 consecutive TCP ports + 3 UDP ports, useful when a firewall is involved.

## 6. Troubleshooting

| Symptom | Cause / solution |
|---|---|
| The PC does not appear on the iPhone | firewall (dedicated button), Public network profile, different Wi-Fi, or client isolation enabled on the box |
| The PC appears then disappears | mDNS UDP 5353 blocked, or conflicting Bonjour/mDNS: try `uxplay -d` in a console |
| Frozen picture, sound OK | video TCP stream interrupted (unstable Wi-Fi); the engine resets after 5 NTP timeouts |
| No sound | `wasapisink` missing → set `"AudioSink": "directsoundsink"` |
| Black screen on Apple TV/Netflix content | DRM, not supported |
| Window too large / unwanted full screen | untick "Full screen" if enabled, or `FitIPhoneWindow: true` |
| iPad picture has bars / window is too narrow | the shape follows the stream: check the `geometry is (w,h)=…` line in the log; `FitIPhoneWindow: false` leaves the window untouched |
| Screenshot is black | the window was minimized or fully covered by a protected surface; bring it back and retry |
| Stuttering | run "Measure" then pick the recommended profile (e.g. "Responsive" 720p60) |
| Smooth but lagging (~0.2 s) | tick "Minimum latency" (`-vsync no`) |

## 7. Checks performed

* `dotnet build`: **0 warnings, 0 errors**.
* `AirMirror.exe --selftest`: **16 checks** (English report, exit code = number of failures)
  — persisted settings, engine arguments, device geometry parsing (iPhone 498x1080 →
  0.461:1 = 9:19.5, iPad 1640x2360 → 0.695:1 = 3:4), stream statistics filtering, blank
  frame rejection,
  `uxplay.exe` located (`engine\uxplay.exe`), GStreamer DLLs located (next to the engine,
  or `C:\msys64\ucrt64\bin` as a fallback), default audio device, volume read/write (67 %
  read then written back), Win32 window enumeration, network latency measurement, engine
  port check,
  per-process port check (the local listener is seen for the right PID, not for another),
  and package context (packaged MSIX vs unpackaged MSI/portable).
* **Engine built** from UxPlay 1.74 sources (`scripts/build-engine.sh`, output
  `UxPlay version 1.74`), then started alone: it announces its services over **mDNS** (UDP
  socket 5353 owned by `uxplay.exe`) and listens on AirPlay control port **TCP 47101** —
  exactly what makes the PC visible in "Screen Mirroring".
* **Integration**: on startup the app does launch `uxplay.exe` automatically (verified:
  child process + port 47101 listening) and captures its log.
* **Network measurement**: `192.168.1.254: avg 1 ms, jitter 0.3 ms, loss 0 %, link
  865 Mbit/s → 1920x1080 @ 60 fps`.
* **Video pipeline latency** measured with the GStreamer `latency` tracer on UxPlay's exact
  chain (`h264parse ! decoder ! videoconvert ! videoscale ! d3d11videosink`, 1080p,
  120 frames):

  | Chain | Average | p95 | Max |
  |---|---|---|---|
  | `d3d11h264dec` (DXVA) | **2.2 ms** | 4.0 ms | 30 ms (first frame) |
  | `avdec_h264` (software) | 86.6 ms | 224 ms | 238 ms |
  | `d3d11h264dec` + `queue` (as in UxPlay) | 11.1 ms | 47.6 ms | 56.6 ms |

  UxPlay's `queue` only adds waiting when rendering cannot keep up: that is the sign of a
  decoder that is too slow (hence the forced hardware decoding). At 720p DXVA rendering
  drops to 1.2 ms on average.
* **Bench without an iPhone** (`build/livetest/`, disposable, rebuilt on demand): UxPlay's
  exact GStreamer chain replayed with an H.264 stream the size of an iPhone screen
  (`videotestsrc` 1170x2532@60 → `mfh264enc` → `h264parse` → `d3d11h264dec` →
  `videoconvert` → `videoscale` → `d3d11videosink force-aspect-ratio=true sync=true`):
  **786 frames in 14 s (~60 fps), no frame lost, no negotiation error**.
* **Window frame measured** on the real `d3d11videosink` window: the Windows frame is
  **39 px** at the top and 8 px on each side at 100 % — not 31 px as assumed. Fixed: the
  frame is now **measured on the window itself** (`GetWindowRect` − `GetClientRect`)
  instead of being hard-coded, and the computation uses the client area. Verified with
  `SetWindowPos` on that window during a stream: `client=546x1183`, ratio
  **0.4615 = 9/19.5**, still stable 4 s later (the sink does not take the size back).
* **Sound**: UxPlay's audio chain (`audioconvert ! audioresample quality=10 ! level !
  wasapisink sync=true`) starts and ends without error on the default device
  (`wasapisink`, `faad`, `avdec_aac` all present). The output device is tracked by
  identifier: plugging a headset mid-session does redirect the volume.
* **Engine fallback fixed**: `autovideosink` + `decodebin` are no longer kept for the whole
  session after a startup incident; the intended DXVA settings come back on the next start.
* **Startup diagnostics**: 2.5 s after starting the engine, the app checks by PID that it
  really owns its sockets (TCP 47100-47102 and **UDP 5353 / mDNS**) and writes
  `Network check: … ✓/✗` in the log. Reason: an engine was observed on this machine
  alive and listening without an mDNS socket — invisible to the iPhone, with no error
  message. The per-process distinction is covered by the self-test.
* **Firewall rule**: the app now creates a rule for **all profiles** (`Any`). The test
  Wi-Fi is classified "Public" by Windows: a rule limited to the Private profile would have
  allowed nothing.
* **Published build**: `dotnet publish -c Release -r win-x64 --self-contained true` starts
  from `dist\`, picks up `dist\engine\uxplay.exe`, and its log shows
  `Network check: TCP 47101 ✓ • mDNS (UDP 5353) ✓`. (Single-file publish is not usable,
  see §3 c.)
* **Self-sufficient engine**: with the GStreamer runtime bundled (§3 b), a run from a folder
  copied elsewhere loads **187 modules from that folder and 0 from `C:\msys64`** (44
  plugins), and the ports listen normally: the target PC needs no MSYS2 at all.
* **Installer**: `AirMirror-Setup.msi` (WiX, per user, 114 MB) installed silently
  (`msiexec /i … /qn`, exit 0) into `%LOCALAPPDATA%\AirMirror`, created both shortcuts,   and the installed app started with the same self-sufficient engine. Uninstall
  (`msiexec /x … /qn`, exit 0) removed the folder, both shortcuts and the registry keys,
  and kept `%APPDATA%\AirMirror`; its uninstall entry is registered under HKLM.
* **Real iPhone connection**: an iPhone (iPhone17,3, `AirPlay/1005.13.1`) discovered the PC
  and mirrored to it — `connection request from … (iPhone17,3) with deviceID = …`, then
  `raop_rtp_mirror starting mirroring`, `codec is h264: geometry is (w,h)=(498,1080)` and
  `encoderCurrentFPS = 60` in the iPhone's stream statistics. The mirror window came up at
  **544x1183** (9:19.5 client area) and the app logged `Client connected: mirror window
  found.` / `iPhone-shaped mirror window (544x1183).`
* **Screenshot verified on a real window** (disposable `build/capturetest/` harness
  compiled against `ScreenCapture.cs`): a 640x400 WPF window captured through
  `PrintWindow` + `PW_RENDERFULLCONTENT` produced a **132 808-byte PNG** with a valid
  signature, written to `Pictures\AirMirror\`. The blank-frame guard is covered by the
  self-test (all-black rejected, uniform grey kept).
* **Recording removed after measurement** (see §4.3): `-mp4` creates the file but writes
  0 byte, checked during a live 60 fps session and again after the device disconnected.
* **Live session measured** (iPhone, 60 fps): mirror window `403x877` with a **387x838**
  client area, i.e. **0.4618 = 9/19.5**; the phone reported `submitSurfaceFPS 60`,
  `sentFramesAvg 60`, `encoderDropFPS 0` and `rttAvg 19 ms`. Screenshot from that session:
  a 385 KB PNG at 387x838.
* **Idle cost measured** (engine running, no client): app **78 ms of CPU over 20 s**
  (0.39 % of one core), engine 63 ms, 144 MB / 14 threads; over a 60 s soak the working set
  stayed between 132 and 140 MB with no thread growth, and the CPU rate settled at
  ~190 ms per 30 s once the UI-automation client used for the test was gone (its first
  samples are inflated by the automation peers it builds).
* **mDNS state surfaced**: the app now checks by PID every 10 s that the engine owns
  UDP 5353 and says `mDNS (UDP 5353) bound by the engine: the PC is discoverable.`; when
  it does not, the status line switches to "Invisible — mDNS port taken" and names the
  process. Reproducing that failure on demand was not possible: Windows lets the engine
  share the socket (SO_REUSEADDR) even against an "exclusive" holder, and the real loss
  happens only with a process that refuses sharing.
* **Bugs found and fixed in the optimisation pass** (each one verified):
  * every engine restart ran `Kill` + `WaitForExit(3000)` **on the UI thread**: changing
    the quality profile, disconnecting or renaming the receiver could
    freeze the window for up to 3 s. Restarts now run on a worker thread with the buttons
    disabled meanwhile — measured: **worst UI response 42 ms** while a restart was running.
  * a second copy of the app started a second engine that could not bind the ports while
    its window still claimed "Ready": a session mutex now refuses it (verified: dialog,
    exit code **1**, one engine left).
  * the volume label used `InvariantCulture` (`63.4 %`) in a French UI; it now follows the
    system culture (**75,8 %**).
  * automatic quality: an iPhone that ignores ICMP looked like 100 % loss and forced the
    **Eco** profile. The probe now falls back to the router in that case.
  * the log box is no longer rewritten while a text selection is active (lines keep being
    queued, none are lost).
* **Startup and shutdown measured**: window visible at **1.1–2.4 s** (median 1725 ms over
  6 warm launches), engine started ~30 ms later, close in **277 ms** with no orphan
  engine. `PublishReadyToRun=true` was tried and **rejected**: median **2086 ms** against
  1725 ms — slower, because startup is dominated by loading the self-contained runtime,
  not by JITing this assembly.
* **Idle cost after the fixes**: 0.86 %, then 0.39 %, then 0.23 % of one core over three
  20 s windows (settling), 139 MB, 13–16 threads.
* **Not verified**: end-to-end latency (glass-to-glass) with a real iPhone, the visual
  effect of each profile under load, how the frame behaves on a display with scaling
  > 100 % (it is measured there, so tracked, but not tested), and **an iPad session**:
  no iPad was available, so the geometry parsing and the 4:3 shape are exercised by
  unit-level checks, not by a device.

See §2 for the licensing limits before distributing anything.
