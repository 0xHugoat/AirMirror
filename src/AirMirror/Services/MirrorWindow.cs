using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;

namespace AirMirror.Services;

/// <summary>
/// Contrôle de la fenêtre vidéo créée par GStreamer (le miroir lui-même).
/// Objectif : une fenêtre au format iPhone, déplaçable, jamais plein écran
/// par défaut — le plein écran reste une action explicite de l'utilisateur.
/// </summary>
public static class MirrorWindow
{
    private const int GwlStyle = -16;
    private const int GwOwner = 4;

    private const int WsCaption = 0x00C00000;
    private const int WsThickFrame = 0x00040000;
    private const int WsSysMenu = 0x00080000;
    private const int WsMinimizeBox = 0x00020000;
    private const int WsMaximizeBox = 0x00010000;
    private const int WsPopup = unchecked((int)0x80000000);
    private const int WsOverlappedWindow =
        WsCaption | WsThickFrame | WsSysMenu | WsMinimizeBox | WsMaximizeBox;

    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpFrameChanged = 0x0020;
    private const uint SwpShowWindow = 0x0040;

    private const int SwRestore = 9;
    private const int SwShownormal = 1;

    /// <summary>Proportion d'écran visée pour une fenêtre « iPhone » (h / l).</summary>
    private const double PhoneRatio = 19.5 / 9.0;

    // Marges observées sur une fenêtre Windows 11 standard à 100 % : 39 px de
    // bordure haute, 8 px de cadre de chaque côté. Elles servent uniquement de
    // repli quand la fenêtre n'a pas encore de zone cliente mesurable.
    private const int FallbackCaptionHeight = 39;
    private const int FallbackFrameWidth = 8;

    private static readonly IntPtr HwndTopMost = new(-1);
    private static readonly IntPtr HwndNoTopMost = new(-2);
    private static readonly IntPtr MonitorDefaultToNearest = new(2);

    private sealed class SavedFrame
    {
        public int Style;
        public int Left, Top, Width, Height;
    }

    private static readonly Dictionary<IntPtr, SavedFrame> FullscreenFrames = new();

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsZoomed(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int command);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindow(IntPtr hWnd, uint command);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);

    [DllImport("user32.dll")]
    private static extern bool GetClientRect(IntPtr hWnd, out RECT rect);

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hWnd, int index);

    [DllImport("user32.dll")]
    private static extern int SetWindowLong(IntPtr hWnd, int index, int newValue);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr insertAfter,
        int x, int y, int cx, int cy, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool SetWindowText(IntPtr hWnd, string text);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hWnd, IntPtr flags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MONITORINFO info);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public int dwFlags;
    }

    /// <summary>Fenêtre principale (non possédée, visible) du processus uxplay.</summary>
    public static IntPtr Find(int processId)
    {
        var best = IntPtr.Zero;
        var bestArea = 0L;

        EnumWindows((hWnd, _) =>
        {
            GetWindowThreadProcessId(hWnd, out var pid);
            if (pid != (uint)processId)
            {
                return true;
            }

            if (!IsWindowVisible(hWnd) || GetWindow(hWnd, GwOwner) != IntPtr.Zero)
            {
                return true;
            }

            if (!GetWindowRect(hWnd, out var rect))
            {
                return true;
            }

            var area = (long)(rect.Right - rect.Left) * (rect.Bottom - rect.Top);
            if (area > bestArea)
            {
                bestArea = area;
                best = hWnd;
            }

            return true;
        }, IntPtr.Zero);

        return bestArea > 0 ? best : IntPtr.Zero;
    }

    public static int CountVisibleTopLevel()
    {
        var count = 0;
        EnumWindows((hWnd, _) =>
        {
            if (IsWindowVisible(hWnd) && GetWindow(hWnd, GwOwner) == IntPtr.Zero)
            {
                count++;
            }

            return true;
        }, IntPtr.Zero);
        return count;
    }

    public static void SetTitle(IntPtr hWnd, string title) => SetWindowText(hWnd, title);

    public static void Activate(IntPtr hWnd) => SetForegroundWindow(hWnd);

    public static void SetTopMost(IntPtr hWnd, bool on)
    {
        if (hWnd == IntPtr.Zero)
        {
            return;
        }

        // SWP_NOZORDER annulerait le changement de plan : on ne l'utilise pas ici.
        SetWindowPos(hWnd, on ? HwndTopMost : HwndNoTopMost, 0, 0, 0, 0,
            SwpNoSize | SwpNoMove | SwpNoActivate);
    }

    /// <summary>
    /// Donne à la fenêtre miroir un format iPhone (9:19,5), centré, occupant
    /// ~85 % de la hauteur de l'écran. Fenêtré, donc déplaçable et redimensionnable.
    /// </summary>
    public static bool ApplyPortrait(IntPtr hWnd)
    {
        if (hWnd == IntPtr.Zero || IsIconic(hWnd) || !IsWindow(hWnd))
        {
            return false;
        }

        // Une fenêtre maximisée ignorerait SetWindowPos : on la restaure d'abord.
        if (IsZoomed(hWnd))
        {
            ShowWindow(hWnd, SwRestore);
        }

        var (width, height) = PortraitSize(hWnd);
        var work = WorkArea(hWnd);
        var x = work.Left + ((work.Right - work.Left) - width) / 2;
        var y = work.Top + Math.Max(0, ((work.Bottom - work.Top) - height) / 2);

        return SetWindowPos(hWnd, IntPtr.Zero, x, y, width, height, SwpNoZOrder | SwpNoActivate);
    }

    /// <summary>
    /// Taille cible « format iPhone » pour l'écran courant. Le calcul porte sur
    /// la zone *cliente* (là où la vidéo s'affiche) : c'est elle qui doit avoir
    /// le rapport 9:19,5, sinon l'image est entourée de bandes noires.
    /// </summary>
    private static (int Width, int Height) PortraitSize(IntPtr hWnd)
    {
        var work = WorkArea(hWnd);
        var workHeight = work.Bottom - work.Top;
        var workWidth = work.Right - work.Left;
        var (frameWidth, nonClientHeight) = NonClient(hWnd);

        var height = (int)(workHeight * 0.85);
        var clientHeight = Math.Max(240, height - nonClientHeight);
        var clientWidth = (int)(clientHeight / PhoneRatio);
        var width = clientWidth + frameWidth;

        var maxWidth = (int)(workWidth * 0.9);
        if (width > maxWidth)
        {
            width = maxWidth;
            clientWidth = Math.Max(120, width - frameWidth);
            clientHeight = (int)(clientWidth * PhoneRatio);
            height = clientHeight + nonClientHeight;
        }

        return (width, height);
    }

    /// <summary>
    /// Épaisseur réelle du cadre de la fenêtre (bordure + barre de titre),
    /// mesurée sur la fenêtre elle-même : elle dépend du thème et de la mise à
    /// l'échelle de l'écran, une constante en pixels serait fausse ailleurs.
    /// </summary>
    private static (int FrameWidth, int NonClientHeight) NonClient(IntPtr hWnd)
    {
        if (hWnd != IntPtr.Zero &&
            GetWindowRect(hWnd, out var window) &&
            GetClientRect(hWnd, out var client) &&
            client.Right > 0 && client.Bottom > 0)
        {
            var frameWidth = (window.Right - window.Left) - (client.Right - client.Left);
            var nonClientHeight = (window.Bottom - window.Top) - (client.Bottom - client.Top);

            if (frameWidth is >= 0 and <= 64 && nonClientHeight is >= 0 and <= 160)
            {
                return (frameWidth, nonClientHeight);
            }
        }

        return (FallbackFrameWidth, FallbackCaptionHeight);
    }

    /// <summary>Vrai si la fenêtre a déjà (à peu près) le format iPhone visé.</summary>
    public static bool IsPortraitSized(IntPtr hWnd, int tolerance)
    {
        if (hWnd == IntPtr.Zero || IsZoomed(hWnd) || !GetWindowRect(hWnd, out var rect))
        {
            return false;
        }

        var (width, height) = PortraitSize(hWnd);
        return Math.Abs(rect.Right - rect.Left - width) <= tolerance &&
               Math.Abs(rect.Bottom - rect.Top - height) <= tolerance;
    }

    /// <summary>
    /// Vrai si la fenêtre dépasse franchement l'espace de travail : signe que
    /// GStreamer l'a redimensionnée (première image, rotation) et qu'il faut
    /// réapplquer le format iPhone même après les tentatives initiales.
    /// </summary>
    public static bool IsOversized(IntPtr hWnd)
    {
        if (hWnd == IntPtr.Zero || !GetWindowRect(hWnd, out var rect))
        {
            return false;
        }

        var work = WorkArea(hWnd);
        var workWidth = work.Right - work.Left;
        var workHeight = work.Bottom - work.Top;

        return (rect.Right - rect.Left) > workWidth * 0.92 ||
               (rect.Bottom - rect.Top) > workHeight * 0.96;
    }

    public static (int Width, int Height) SizeOf(IntPtr hWnd) =>
        GetWindowRect(hWnd, out var rect) ? (rect.Right - rect.Left, rect.Bottom - rect.Top) : (0, 0);

    /// <summary>Oublie les fenêtres détruites (sinon le plein écran garde des entrées mortes).</summary>
    public static void PruneClosedWindows()
    {
        foreach (var dead in FullscreenFrames.Keys.Where(key => !IsWindow(key)).ToList())
        {
            FullscreenFrames.Remove(dead);
        }
    }

    public static bool IsFullscreen(IntPtr hWnd) =>
        hWnd != IntPtr.Zero && FullscreenFrames.ContainsKey(hWnd);

    public static void ToggleFullscreen(IntPtr hWnd)
    {
        if (hWnd == IntPtr.Zero)
        {
            return;
        }

        if (FullscreenFrames.TryGetValue(hWnd, out var saved))
        {
            SetWindowLong(hWnd, GwlStyle, saved.Style);
            SetWindowPos(hWnd, IntPtr.Zero, saved.Left, saved.Top, saved.Width, saved.Height,
                SwpNoZOrder | SwpNoActivate | SwpFrameChanged | SwpShowWindow);
            FullscreenFrames.Remove(hWnd);
            return;
        }

        GetWindowRect(hWnd, out var rect);
        var style = GetWindowLong(hWnd, GwlStyle);

        FullscreenFrames[hWnd] = new SavedFrame
        {
            Style = style,
            Left = rect.Left,
            Top = rect.Top,
            Width = rect.Right - rect.Left,
            Height = rect.Bottom - rect.Top
        };

        var monitor = MonitorFromWindow(hWnd, MonitorDefaultToNearest);
        var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        var area = GetMonitorInfo(monitor, ref info) ? info.rcMonitor : rect;

        SetWindowLong(hWnd, GwlStyle, (style & ~WsOverlappedWindow) | WsPopup);
        SetWindowPos(hWnd, IntPtr.Zero, area.Left, area.Top,
            area.Right - area.Left, area.Bottom - area.Top,
            SwpNoZOrder | SwpFrameChanged | SwpShowWindow);
    }

    private static RECT WorkArea(IntPtr hWnd)
    {
        var monitor = MonitorFromWindow(hWnd, MonitorDefaultToNearest);
        var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        if (GetMonitorInfo(monitor, ref info))
        {
            return info.rcWork;
        }

        return new RECT { Left = 0, Top = 0, Right = 1280, Bottom = 720 };
    }
}
