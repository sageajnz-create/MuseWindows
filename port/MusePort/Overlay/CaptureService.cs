using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;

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
