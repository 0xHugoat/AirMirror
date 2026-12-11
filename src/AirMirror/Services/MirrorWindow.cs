using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;

namespace AirMirror.Services;

/// <summary>
/// Control of the video window created by GStreamer (the mirror itself).
/// Goal: an iPhone-shaped window, movable, never full screen by default —
/// full screen stays an explicit user action.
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

    /// <summary>
    /// Default shape when the client has not told us its geometry yet: an iPhone in
    /// portrait (9:19.5), expressed as width / height.
    /// </summary>
    public const double DefaultAspect = 9.0 / 19.5;

    // Margins observed on a standard Windows 11 window at 100 %: 39 px of top
    // border, 8 px of frame on each side. They are only a fallback when the
    // window has no measurable client area yet.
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

    /// <summary>Main (unowned, visible) window of the uxplay process.</summary>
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

    /// <summary>Cheap liveness check (no enumeration): used instead of rescanning every tick.</summary>
    public static bool IsAlive(IntPtr hWnd) => hWnd != IntPtr.Zero && IsWindow(hWnd);

    /// <summary>True when the user maximized the mirror window.</summary>
    public static bool IsMaximized(IntPtr hWnd) => hWnd != IntPtr.Zero && IsZoomed(hWnd);

    public static void SetTitle(IntPtr hWnd, string title) => SetWindowText(hWnd, title);

    public static void Activate(IntPtr hWnd) => SetForegroundWindow(hWnd);

    public static void SetTopMost(IntPtr hWnd, bool on)
    {
        if (hWnd == IntPtr.Zero)
        {
            return;
        }

        // SWP_NOZORDER would cancel the z-order change: not used here.
        SetWindowPos(hWnd, on ? HwndTopMost : HwndNoTopMost, 0, 0, 0, 0,
            SwpNoSize | SwpNoMove | SwpNoActivate);
    }

    /// <summary>
    /// Gives the mirror window the shape of the client's video (aspect = width / height),
    /// centered and taking ~85 % of the screen height.
    /// An iPhone in portrait is 9:19.5, an iPad 3:4 in portrait or 4:3 in landscape:
    /// forcing one ratio would leave black bars on the other device.
    /// </summary>
    public static bool ApplyAspect(IntPtr hWnd, double aspect)
    {
        if (hWnd == IntPtr.Zero || IsIconic(hWnd) || !IsWindow(hWnd))
        {
            return false;
        }

        // A maximized window would ignore SetWindowPos: restore it first.
        if (IsZoomed(hWnd))
        {
            ShowWindow(hWnd, SwRestore);
        }

        var (width, height) = AspectSize(hWnd, aspect);
        var work = WorkArea(hWnd);
        var x = work.Left + ((work.Right - work.Left) - width) / 2;
        var y = work.Top + Math.Max(0, ((work.Bottom - work.Top) - height) / 2);

        return SetWindowPos(hWnd, IntPtr.Zero, x, y, width, height, SwpNoZOrder | SwpNoActivate);
    }

    /// <summary>
    /// Target size for a given video aspect. The computation uses the *client* area
    /// (where the video shows): that is what must match the device, otherwise the
    /// picture gets black bars.
    /// </summary>
    private static (int Width, int Height) AspectSize(IntPtr hWnd, double aspect)
    {
        var work = WorkArea(hWnd);
        var workWidth = Math.Max(320, work.Right - work.Left);
        var workHeight = Math.Max(240, work.Bottom - work.Top);
        var (frameWidth, nonClientHeight) = NonClient(hWnd);

        // Sanity bounds: a corrupted geometry line must not produce a 4000 px window.
        aspect = Math.Clamp(aspect, 0.33, 3.0);

        var clientHeight = workHeight * 0.85 - nonClientHeight;
        var clientWidth = clientHeight * aspect;

        var maxClientWidth = workWidth * 0.9 - frameWidth;
        if (clientWidth > maxClientWidth)
        {
            clientWidth = maxClientWidth;
            clientHeight = clientWidth / aspect;
        }

        var maxClientHeight = workHeight * 0.92 - nonClientHeight;
        if (clientHeight > maxClientHeight)
        {
            clientHeight = maxClientHeight;
            clientWidth = clientHeight * aspect;
        }

        clientWidth = Math.Max(160, clientWidth);
        clientHeight = Math.Max(120, clientHeight);

        return ((int)Math.Round(clientWidth + frameWidth),
                (int)Math.Round(clientHeight + nonClientHeight));
    }

    /// <summary>
    /// Real thickness of the window frame (border + title bar), measured on the
    /// window itself: it depends on the theme and on the display scaling, a
    /// pixel constant would be wrong elsewhere.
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

    /// <summary>True if the window already has (roughly) the shape of the given aspect.</summary>
    public static bool IsAspectSized(IntPtr hWnd, double aspect, int tolerance)
    {
        if (hWnd == IntPtr.Zero || IsZoomed(hWnd) || !GetWindowRect(hWnd, out var rect))
        {
            return false;
        }

        var (width, height) = AspectSize(hWnd, aspect);
        return Math.Abs(rect.Right - rect.Left - width) <= tolerance &&
               Math.Abs(rect.Bottom - rect.Top - height) <= tolerance;
    }

    /// <summary>
    /// True if the window clearly exceeds the work area: a sign that GStreamer
    /// resized it (first frame, rotation) and that the iPhone shape must be
    /// applied again even after the initial attempts.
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

    /// <summary>Forgets destroyed windows (otherwise full screen keeps dead entries).</summary>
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
