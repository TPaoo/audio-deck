using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace AudioDeck.Tray;

/// <summary>
/// Renders the minimalist 6-bar transparent vertical waveform icon for AUDIO-DECK.
/// Pixel-crisp at 16x16, 24x24, 32x32, and 48x48 DPI scales.
/// Automatically adapts color to Windows 11 taskbar theme (SystemUsesLightTheme):
///   0 (Dark taskbar)  -> #F2EFE9 light bars on transparent background
///   1 (Light taskbar) -> #141413 graphite bars on transparent background
/// Muted state dims bars and adds a subtle #E5391B dot in the bottom-right corner.
/// </summary>
internal static class TrayIconFactory
{
    private const string ThemeRegPath = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
    private const string ThemeValueName = "SystemUsesLightTheme";

    private static readonly Color DarkTaskbarBar = Color.FromArgb(0xFF, 0xF2, 0xEF, 0xE9);
    private static readonly Color LightTaskbarBar = Color.FromArgb(0xFF, 0x14, 0x14, 0x13);
    private static readonly Color RecRed = Color.FromArgb(0xFF, 0xE5, 0x39, 0x1B);

    // Exact 6-bar height ratios left-to-right (vertically centered):
    // 1: 28%, 2: 62%, 3: 92% (peak), 4: 62%, 5: 34%, 6: 18%
    private static readonly double[] BarRatios = { 0.28, 0.62, 0.92, 0.62, 0.34, 0.18 };

    public static bool IsLightTaskbar()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(ThemeRegPath, false);
            if (key?.GetValue(ThemeValueName) is int val)
            {
                return val != 0;
            }
        }
        catch { }
        return false; // Default to dark taskbar on Windows 11
    }

    public static Icon CreateAdaptiveTrayIcon(bool muted, string? saveFaviconPath = null)
    {
        bool lightTaskbar = IsLightTaskbar();
        Color barColor = lightTaskbar ? LightTaskbarBar : DarkTaskbarBar;

        // Pick crisp native small icon size matching current Windows tray DPI
        int targetSize = GetSystemSmallIconSize();
        using var bmp = DrawWaveformBitmap(targetSize, barColor, muted);
        Icon trayIcon = BitmapToIcon(bmp);

        if (!string.IsNullOrWhiteSpace(saveFaviconPath))
        {
            try
            {
                WriteMultiSizeIco(saveFaviconPath, LightTaskbarBar, muted: false);
            }
            catch { }
        }

        return trayIcon;
    }

    public static void WriteMultiSizeIco(string filePath, Color barColor, bool muted = false)
    {
        using var b16 = DrawWaveformBitmap(16, barColor, muted);
        using var b24 = DrawWaveformBitmap(24, barColor, muted);
        using var b32 = DrawWaveformBitmap(32, barColor, muted);
        using var b48 = DrawWaveformBitmap(48, barColor, muted);

        byte[] icoBytes = BuildIcoBytes(b16, b24, b32, b48);
        string? dir = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        File.WriteAllBytes(filePath, icoBytes);
    }

    private static int GetSystemSmallIconSize()
    {
        int sm = GetSystemMetrics(49); // SM_CXSMICON (16 at 100%, 20 at 125%, 24 at 150%, 32 at 200%)
        if (sm >= 30) return 32;
        if (sm >= 20) return 24;
        return 16;
    }

    private static Icon BitmapToIcon(Bitmap bmp)
    {
        IntPtr hIcon = bmp.GetHicon();
        try
        {
            using var temp = Icon.FromHandle(hIcon);
            return (Icon)temp.Clone();
        }
        finally
        {
            DestroyIcon(hIcon);
        }
    }

    internal static Bitmap DrawWaveformBitmap(int size, Color baseColor, bool muted)
    {
        var bmp = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        g.Clear(Color.Transparent);
        g.SmoothingMode = SmoothingMode.None;
        g.InterpolationMode = InterpolationMode.NearestNeighbor;
        g.PixelOffsetMode = PixelOffsetMode.Half;

        Color effectiveColor = muted
            ? Color.FromArgb(135, baseColor.R, baseColor.G, baseColor.B)
            : baseColor;

        // Pixel-aligned bar width, spacing, and exact integer heights per DPI tier
        int barW;
        int gap;
        int startX;
        int[] heights;

        if (size <= 16)
        {
            barW = 1;
            gap = 1;
            startX = 2; // 6*1 + 5*1 = 11px -> centered in 16px
            heights = new[] { 4, 10, 14, 10, 6, 2 };
        }
        else if (size <= 24)
        {
            barW = 2;
            gap = 2;
            startX = 1; // 6*2 + 5*2 = 22px -> centered in 24px
            heights = new[] { 6, 14, 22, 14, 8, 4 };
        }
        else if (size <= 32)
        {
            barW = 2;
            gap = 3;
            startX = 2; // 6*2 + 5*3 = 27px -> slender & centered in 32px
            heights = new[] { 8, 20, 28, 20, 10, 6 };
        }
        else
        {
            barW = Math.Max(2, (int)Math.Round(size * 0.065));
            gap = Math.Max(2, (int)Math.Round(size * 0.085));
            int totalW = (6 * barW) + (5 * gap);
            startX = (size - totalW) / 2;
            heights = BarRatios
                .Select(r => Math.Max(2, (int)Math.Round(size * r) & ~1))
                .ToArray();
        }

        using var barBrush = new SolidBrush(effectiveColor);
        for (int i = 0; i < 6; i++)
        {
            int x = startX + i * (barW + gap);
            int h = Math.Min(size - 2, Math.Max(2, heights[i]));
            int y = (size - h) / 2;
            g.FillRectangle(barBrush, x, y, barW, h);
        }

        if (muted)
        {
            int dotSize = size <= 16 ? 4 : size <= 24 ? 5 : 7;
            int dx = size - dotSize - 1;
            int dy = size - dotSize - 1;
            using var redBrush = new SolidBrush(RecRed);
            g.FillRectangle(redBrush, dx, dy, dotSize, dotSize);
        }

        return bmp;
    }

    private static byte[] BuildIcoBytes(params Bitmap[] bitmaps)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms);

        bw.Write((ushort)0);
        bw.Write((ushort)1);
        bw.Write((ushort)bitmaps.Length);

        var pngBlobs = new List<byte[]>(bitmaps.Length);
        foreach (var bmp in bitmaps)
        {
            using var pms = new MemoryStream();
            bmp.Save(pms, ImageFormat.Png);
            pngBlobs.Add(pms.ToArray());
        }

        int offset = 6 + (16 * bitmaps.Length);
        for (int i = 0; i < bitmaps.Length; i++)
        {
            var bmp = bitmaps[i];
            var blob = pngBlobs[i];
            bw.Write((byte)(bmp.Width >= 256 ? 0 : bmp.Width));
            bw.Write((byte)(bmp.Height >= 256 ? 0 : bmp.Height));
            bw.Write((byte)0);
            bw.Write((byte)0);
            bw.Write((ushort)1);
            bw.Write((ushort)32);
            bw.Write(blob.Length);
            bw.Write(offset);
            offset += blob.Length;
        }

        foreach (var blob in pngBlobs)
        {
            bw.Write(blob);
        }

        bw.Flush();
        return ms.ToArray();
    }

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);
}
