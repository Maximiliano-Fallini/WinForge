using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace WinForge.Component.Capturas;

/// <summary>
/// Motor de captura e imagen: copia la pantalla, dibuja el cursor si se pide,
/// guarda en PNG/JPEG/BMP, copia al portapapeles y aplica el pixelado del editor.
/// </summary>
internal static class CaptureEngine
{
    private const int CURSOR_SHOWING = 0x0001;
    private const uint DI_NORMAL = 0x0003;

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CURSORINFO
    {
        public int cbSize;
        public int flags;
        public IntPtr hCursor;
        public POINT ptScreenPos;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ICONINFO
    {
        public int fIcon;
        public int xHotspot;
        public int yHotspot;
        public IntPtr hbmMask;
        public IntPtr hbmColor;
    }

    [DllImport("user32.dll")]
    private static extern bool GetCursorInfo(ref CURSORINFO pci);

    [DllImport("user32.dll")]
    private static extern bool GetIconInfo(IntPtr hIcon, out ICONINFO piconinfo);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DrawIconEx(IntPtr hdc, int xLeft, int yTop, IntPtr hIcon,
        int cxWidth, int cyWidth, uint istepIfAniCur, IntPtr hbrFlickerFreeDraw, uint diFlags);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr hObject);

    private static readonly object ClipboardLock = new();

    /// <summary>Captura un rectángulo de la pantalla en píxeles reales.</summary>
    public static Bitmap CaptureRect(Rectangle bounds, bool includeCursor)
    {
        if (bounds.Width <= 0 || bounds.Height <= 0)
            throw new InvalidOperationException("El área de captura es inválida.");

        var bmp = new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format32bppArgb);
        try
        {
            using (var g = Graphics.FromImage(bmp))
            {
                g.CopyFromScreen(bounds.Location, Point.Empty, bounds.Size, CopyPixelOperation.SourceCopy);
                if (includeCursor) DrawCursor(g, bounds);
            }
            return bmp;
        }
        catch
        {
            bmp.Dispose();
            throw;
        }
    }

    /// <summary>Dibuja el cursor actual (si está visible) en su posición real con su hotspot.</summary>
    private static void DrawCursor(Graphics g, Rectangle bounds)
    {
        try
        {
            var ci = new CURSORINFO { cbSize = Marshal.SizeOf<CURSORINFO>() };
            if (!GetCursorInfo(ref ci)) return;
            if ((ci.flags & CURSOR_SHOWING) == 0 || ci.hCursor == IntPtr.Zero) return;

            if (!GetIconInfo(ci.hCursor, out var ii)) return;
            try
            {
                // ptScreenPos es la punta (hotspot); DrawIconEx dibuja desde la esquina superior izquierda.
                int x = ci.ptScreenPos.X - ii.xHotspot - bounds.Left;
                int y = ci.ptScreenPos.Y - ii.yHotspot - bounds.Top;
                if (x > bounds.Width || y > bounds.Height || x < -256 || y < -256) return;

                IntPtr hdc = g.GetHdc();
                try
                {
                    DrawIconEx(hdc, x, y, ci.hCursor, 0, 0, 0, IntPtr.Zero, DI_NORMAL);
                }
                finally
                {
                    g.ReleaseHdc(hdc);
                }
            }
            finally
            {
                if (ii.hbmMask != IntPtr.Zero) DeleteObject(ii.hbmMask);
                if (ii.hbmColor != IntPtr.Zero) DeleteObject(ii.hbmColor);
            }
        }
        catch
        {
            // Si falla el dibujo del cursor, la captura sigue sin cursor.
        }
    }

    /// <summary>Copia la imagen al portapapeles, reintentando si otra app lo tiene bloqueado.</summary>
    public static bool TryCopyToClipboard(Bitmap bmp)
    {
        lock (ClipboardLock)
        {
            for (int attempt = 0; attempt < 10; attempt++)
            {
                try
                {
                    Clipboard.SetImage(bmp);
                    return true;
                }
                catch (ExternalException)
                {
                    Thread.Sleep(35);
                }
                catch
                {
                    return false;
                }
            }
            return false;
        }
    }

    /// <summary>Guarda una captura nueva en la carpeta configurada con un nombre único.</summary>
    public static string SaveNewFile(Bitmap bmp, CapturasConfig cfg, DateTime? when = null)
    {
        string folder = cfg.EffectiveSaveFolder;
        Directory.CreateDirectory(folder);

        string stamp = (when ?? DateTime.Now).ToString("yyyy-MM-dd_HH-mm-ss");
        string ext = CapturasConfig.Extension(cfg.Format);
        string path = Path.Combine(folder, $"Captura_{stamp}{ext}");
        for (int n = 2; File.Exists(path) && n < 1000; n++)
            path = Path.Combine(folder, $"Captura_{stamp}_{n}{ext}");

        SaveBitmap(bmp, path, cfg.Format, cfg.JpegQuality);
        return path;
    }

    /// <summary>Guarda un bitmap en el formato indicado ("png", "jpg", "bmp").</summary>
    public static void SaveBitmap(Bitmap bmp, string path, string format, int jpegQuality)
    {
        format = CapturasConfig.NormalizeFormat(format);
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);

        if (format == "jpg")
        {
            ImageCodecInfo? codec = ImageCodecInfo.GetImageEncoders()
                .FirstOrDefault(c => c.FormatID == ImageFormat.Jpeg.Guid);
            if (codec != null)
            {
                using var parameters = new EncoderParameters(1);
                parameters.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, (long)Math.Clamp(jpegQuality, 1, 100));
                bmp.Save(path, codec, parameters);
                return;
            }
            bmp.Save(path, ImageFormat.Jpeg);
            return;
        }

        bmp.Save(path, format == "bmp" ? ImageFormat.Bmp : ImageFormat.Png);
    }

    public static string FormatFromPath(string path, string fallback)
    {
        string ext = Path.GetExtension(path).ToLowerInvariant();
        return ext switch
        {
            ".jpg" or ".jpeg" => "jpg",
            ".bmp" => "bmp",
            ".png" => "png",
            _ => CapturasConfig.NormalizeFormat(fallback)
        };
    }

    /// <summary>Crea una miniatura chica para el aviso de captura.</summary>
    public static Bitmap CreateThumbnail(Bitmap source, int maxWidth = 140, int maxHeight = 78)
    {
        double scale = Math.Min((double)maxWidth / source.Width, (double)maxHeight / source.Height);
        if (scale > 1.0) scale = 1.0;
        int w = Math.Max(1, (int)Math.Round(source.Width * scale));
        int h = Math.Max(1, (int)Math.Round(source.Height * scale));
        var thumb = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(thumb);
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.PixelOffsetMode = PixelOffsetMode.Half;
        g.DrawImage(source, new Rectangle(0, 0, w, h));
        return thumb;
    }

    /// <summary>Pixelado tipo mosaico dentro de un rectángulo (coordenadas de imagen).</summary>
    public static void PixelateRegion(Bitmap bmp, Rectangle rect, int blockSize = 12)
    {
        var area = Rectangle.Intersect(rect, new Rectangle(0, 0, bmp.Width, bmp.Height));
        if (area.Width < 2 || area.Height < 2) return;
        blockSize = Math.Max(4, blockSize);

        int bw = Math.Max(1, area.Width / blockSize);
        int bh = Math.Max(1, area.Height / blockSize);
        using var small = new Bitmap(bw, bh, PixelFormat.Format32bppArgb);
        using (var gs = Graphics.FromImage(small))
        {
            gs.InterpolationMode = InterpolationMode.HighQualityBilinear;
            gs.PixelOffsetMode = PixelOffsetMode.Half;
            gs.DrawImage(bmp, new Rectangle(0, 0, bw, bh), area, GraphicsUnit.Pixel);
        }
        using var g = Graphics.FromImage(bmp);
        g.InterpolationMode = InterpolationMode.NearestNeighbor;
        g.PixelOffsetMode = PixelOffsetMode.Half;
        g.DrawImage(small, area);
    }
}
