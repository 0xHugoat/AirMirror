using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace AirMirror.Services;

/// <summary>
/// Screenshot of the mirror window.
///
/// The mirror is drawn by a D3D11 flip model surface: a plain BitBlt of the window area
/// usually returns black. <c>PrintWindow</c> with PW_RENDERFULLCONTENT asks the window to
/// render itself into a bitmap, which works for most composited windows; when the result
/// is still black, the visible screen is captured instead (the window is raised first).
/// </summary>
public static class ScreenCapture
{
    private const uint PwRenderFullContent = 0x00000002;
    private const uint Srccopy = 0x00CC0020;
    private const uint Captureblt = 0x40000000;
    private const int SrcCopyCapture = (int)(Srccopy | Captureblt);

    [DllImport("user32.dll")]
    private static extern bool PrintWindow(IntPtr hWnd, IntPtr hdc, uint flags);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hdc);

    [DllImport("user32.dll")]
    private static extern bool GetClientRect(IntPtr hWnd, out RECT rect);

    [DllImport("user32.dll")]
    private static extern bool ClientToScreen(IntPtr hWnd, ref POINT point);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleBitmap(IntPtr hdc, int width, int height);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr obj);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern bool BitBlt(IntPtr dest, int x, int y, int width, int height,
        IntPtr source, int sourceX, int sourceY, int rop);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X, Y;
    }

    /// <summary>Folder holding screenshots and recordings.</summary>
    public static string PicturesFolder
    {
        get
        {
            var root = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
            if (string.IsNullOrEmpty(root))
            {
                root = AppContext.BaseDirectory;
            }

            var folder = Path.Combine(root, "AirMirror");
            Directory.CreateDirectory(folder);
            return folder;
        }
    }

    /// <summary>
    /// Captures the client area of <paramref name="hWnd"/> to a PNG file.
    /// Returns the path, or null with a reason in <paramref name="error"/>.
    /// </summary>
    public static string? CaptureClientArea(IntPtr hWnd, out string? error, bool useScreenFallback = true)
    {
        error = null;

        if (hWnd == IntPtr.Zero || !GetClientRect(hWnd, out var client))
        {
            error = "no mirror window";
            return null;
        }

        var width = client.Right - client.Left;
        var height = client.Bottom - client.Top;
        if (width < 16 || height < 16)
        {
            error = $"window too small ({width}x{height})";
            return null;
        }

        var screen = GetDC(IntPtr.Zero);
        var memory = CreateCompatibleDC(screen);
        var bitmap = CreateCompatibleBitmap(screen, width, height);
        var previous = SelectObject(memory, bitmap);

        try
        {
            var printed = PrintWindow(hWnd, memory, PwRenderFullContent) && !IsBlank(bitmap, width, height);

            if (!printed && useScreenFallback)
            {
                // Nothing usable from PrintWindow: read what is actually on screen.
                SetForegroundWindow(hWnd);
                System.Threading.Thread.Sleep(150);

                var origin = new POINT();
                ClientToScreen(hWnd, ref origin);
                BitBlt(memory, 0, 0, width, height, screen, origin.X, origin.Y, SrcCopyCapture);
            }

            var frame = ToBitmapSource(bitmap, width, height);
            if (frame is null)
            {
                error = "could not read the bitmap";
                return null;
            }

            if (IsBlank(frame))
            {
                error = "the window rendered black (protected or minimized surface)";
                return null;
            }

            var path = Path.Combine(PicturesFolder,
                $"AirMirror-{DateTime.Now:yyyy-MM-dd_HH-mm-ss}.png");
            Save(frame, path);
            return path;
        }
        finally
        {
            SelectObject(memory, previous);
            DeleteObject(bitmap);
            DeleteDC(memory);
            ReleaseDC(IntPtr.Zero, screen);
        }
    }

    /// <summary>True when the picture carries no information (all black / all white).</summary>
    public static bool IsBlank(BitmapSource source)
    {
        var scaled = new TransformedBitmap(source, new ScaleTransform(32.0 / source.PixelWidth, 32.0 / source.PixelHeight));
        var small = new FormatConvertedBitmap(scaled, PixelFormats.Bgra32, null, 0);

        var stride = small.PixelWidth * 4;
        var pixels = new byte[stride * small.PixelHeight];
        small.CopyPixels(pixels, stride, 0);

        long sum = 0;
        for (var i = 0; i < pixels.Length; i += 4)
        {
            sum += pixels[i] + pixels[i + 1] + pixels[i + 2];
        }

        var average = sum / (double)(pixels.Length / 4) / 3.0;
        return average < 4 || average > 251;
    }

    private static bool IsBlank(IntPtr hBitmap, int width, int height)
    {
        var frame = ToBitmapSource(hBitmap, width, height);
        return frame is null || IsBlank(frame);
    }

    private static BitmapSource? ToBitmapSource(IntPtr hBitmap, int width, int height)
    {
        try
        {
            var frame = Imaging.CreateBitmapSourceFromHBitmap(hBitmap, IntPtr.Zero,
                Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            frame.Freeze();
            return frame;
        }
        catch
        {
            return null;
        }
    }

    private static void Save(BitmapSource frame, string path)
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(frame));
        using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        encoder.Save(stream);
    }
}
