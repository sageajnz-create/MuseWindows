using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace MusePort.Overlay;

/// <summary>
/// Foreground-window capture for Woob overlay Ask mode.
///
/// Pixels only: PrintWindow on the foreground window handle, with a
/// screen-region fallback cropped to that window's bounds. Never the
/// whole desktop by default, never injection, never memory reading.
/// Windows.Graphics.Capture is the planned upgrade path; PrintWindow
/// keeps the MVP dependency-free (no WinRT projection needed).
///
/// Captures save under %LOCALAPPDATA%\MusePort\captures and stay
/// local. Sending one anywhere is the cloud route's explicit step.
/// </summary>
public static class CaptureService
{
    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out Rect rect);

    [DllImport("user32.dll")]
    private static extern bool PrintWindow(IntPtr hWnd, IntPtr hdcBlt, uint nFlags);

    private const uint PwRenderFullContent = 0x00000002;

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    public static string CapturesDir =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "MusePort", "captures");

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    /// <summary>"ProcessName|WindowTitle" of the foreground window (watch-mode gating).</summary>
    public static string ForegroundInfo()
    {
        var hwnd = GetForegroundWindow();
        if (hwnd == IntPtr.Zero) return "|";
        var sb = new StringBuilder(512);
        GetWindowText(hwnd, sb, sb.Capacity);
        var process = "";
        try
        {
            GetWindowThreadProcessId(hwnd, out var pid);
            if (pid != 0) process = Process.GetProcessById((int)pid).ProcessName;
        }
        catch { /* best effort */ }
        return $"{process}|{sb}";
    }

    /// <summary>32x18 grayscale signature of a saved capture, for cheap change detection.</summary>
    public static byte[]? FrameSignature(string path)
    {
        try
        {
            using var bmp = new Bitmap(path);
            using var small = new Bitmap(32, 18, PixelFormat.Format24bppRgb);
            using (var g = Graphics.FromImage(small))
                g.DrawImage(bmp, 0, 0, 32, 18);
            var bytes = new byte[32 * 18];
            for (var y = 0; y < small.Height; y++)
            for (var x = 0; x < small.Width; x++)
            {
                var p = small.GetPixel(x, y);
                bytes[y * 32 + x] = (byte)(0.299 * p.R + 0.587 * p.G + 0.114 * p.B);
            }
            return bytes;
        }
        catch { return null; }
    }

    /// <summary>Mean absolute per-pixel difference (0-255) between two signatures.</summary>
    public static double MeanAbsDiff(byte[] a, byte[] b)
    {
        if (a.Length != b.Length) return 999;
        long sum = 0;
        for (var i = 0; i < a.Length; i++) sum += Math.Abs(a[i] - b[i]);
        return (double)sum / a.Length;
    }

    /// <summary>Capture the foreground window. Returns saved PNG path, or null.</summary>
    public static string? CaptureForegroundWindow()
    {
        var hwnd = GetForegroundWindow();
        if (hwnd == IntPtr.Zero) return null;
        if (!GetWindowRect(hwnd, out var rect)) return null;

        var width = rect.Right - rect.Left;
        var height = rect.Bottom - rect.Top;
        if (width <= 0 || height <= 0) return null;

        using var bitmap = new Bitmap(width, height, PixelFormat.Format32bppArgb);

        var printed = false;
        using (var graphics = Graphics.FromImage(bitmap))
        {
            var hdc = graphics.GetHdc();
            try
            {
                printed = PrintWindow(hwnd, hdc, PwRenderFullContent);
            }
            finally
            {
                graphics.ReleaseHdc(hdc);
            }
        }

        if (!printed || IsBlank(bitmap))
        {
            // Fallback: copy the screen region the window occupies.
            // Still window-bounded, never the full desktop.
            using var graphics = Graphics.FromImage(bitmap);
            graphics.CopyFromScreen(rect.Left, rect.Top, 0, 0,
                new Size(width, height), CopyPixelOperation.SourceCopy);
        }

        Directory.CreateDirectory(CapturesDir);
        var path = Path.Combine(CapturesDir,
            $"ask-{DateTime.Now:yyyyMMdd-HHmmss}.png");
        bitmap.Save(path, ImageFormat.Png);
        return path;
    }

    /// <summary>
    /// Lightweight foreground capture for watch-mode ticks: GDI screen copy
    /// scaled down, WITHOUT PrintWindow. PrintWindow pokes the game window's
    /// own rendering every call (visible hitches in DX/GL games); a screen
    /// copy doesn't interact with the game at all. Quality is plenty for
    /// change detection, and the smaller bitmap encodes fast.
    /// </summary>
    public static string? CaptureForegroundWindowScreenCopy(int maxWidth = 854)
    {
        var hwnd = GetForegroundWindow();
        if (hwnd == IntPtr.Zero) return null;
        if (!GetWindowRect(hwnd, out var rect)) return null;

        var width = rect.Right - rect.Left;
        var height = rect.Bottom - rect.Top;
        if (width <= 0 || height <= 0) return null;

        var scale = Math.Min(1.0, maxWidth / (double)width);
        var smallW = Math.Max(16, (int)(width * scale));
        var smallH = Math.Max(16, (int)(height * scale));

        using var full = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(full))
        {
            try
            {
                g.CopyFromScreen(rect.Left, rect.Top, 0, 0, new Size(width, height), CopyPixelOperation.SourceCopy);
            }
            catch { return null; }
        }

        Directory.CreateDirectory(CapturesDir);
        var path = Path.Combine(CapturesDir, $"ask-{DateTime.Now:yyyyMMdd-HHmmss}.png");
        if (smallW < width)
        {
            using var small = new Bitmap(smallW, smallH, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(small))
            {
                g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                g.DrawImage(full, 0, 0, smallW, smallH);
            }
            small.Save(path, ImageFormat.Png);
        }
        else
        {
            full.Save(path, ImageFormat.Png);
        }
        return path;
    }

    private static bool IsBlank(Bitmap bitmap)
    {
        // PrintWindow can succeed with an all-black frame for some
        // GPU-rendered windows. Sample a coarse grid before trusting it.
        for (var y = 0; y < bitmap.Height; y += Math.Max(1, bitmap.Height / 16))
        for (var x = 0; x < bitmap.Width; x += Math.Max(1, bitmap.Width / 16))
        {
            var pixel = bitmap.GetPixel(x, y);
            if (pixel.R > 8 || pixel.G > 8 || pixel.B > 8) return false;
        }
        return true;
    }
}
