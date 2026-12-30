using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace WinForge.Component.Capturas;

/// <summary>
/// Overlay de selección de región (estilo Lightshot): muestra la pantalla congelada
/// oscurecida, lupa con zoom y color del píxel, tamaño en píxeles y recuadro de selección.
/// Arrastrar y soltar confirma; Esc o clic derecho cancelan.
/// </summary>
internal sealed class RegionOverlayForm : Form
{
    private readonly Bitmap _frozen;
    private readonly Bitmap _dimmed;
    private readonly Font _hintFont;
    private readonly Font _sizeFont;
    private readonly Font _hexFont;
    private readonly string _hintText;

    private Point _start;
    private Point _current;
    private bool _dragging;
    private Point _lastMouse;
    private bool _hasMouse;

    /// <summary>Rectángulo elegido en coordenadas de píxeles de la imagen congelada.</summary>
    public Rectangle SelectedBitmapRect { get; private set; }

    public RegionOverlayForm(Bitmap frozen)
    {
        _frozen = frozen;
        _hintText = Bridge.T("Arrastrá para seleccionar · Esc para cancelar");

        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        AutoScaleMode = AutoScaleMode.None;
        BackColor = Color.Black;
        KeyPreview = true;
        Cursor = Cursors.Cross;
        Text = "WinForgeCapturas";
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.Opaque, true);

        var vs = SystemInformation.VirtualScreen;
        Bounds = vs;
        ClientSize = vs.Size;

        // Fondo ya oscurecido una sola vez: pintar en cada movimiento del mouse sale barato.
        _dimmed = new Bitmap(_frozen.Width, _frozen.Height, PixelFormat.Format32bppPArgb);
        using (var g = Graphics.FromImage(_dimmed))
        {
            g.DrawImageUnscaled(_frozen, 0, 0);
            using var dim = new SolidBrush(Color.FromArgb(115, 0, 0, 0));
            g.FillRectangle(dim, 0, 0, _dimmed.Width, _dimmed.Height);
        }

        _hintFont = new Font("Segoe UI", 9.5f, FontStyle.Regular, GraphicsUnit.Point);
        _sizeFont = new Font("Segoe UI", 9.5f, FontStyle.Bold, GraphicsUnit.Point);
        _hexFont = new Font("Consolas", 8.5f, FontStyle.Regular, GraphicsUnit.Point);
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        try
        {
            var vs = SystemInformation.VirtualScreen;
            Bounds = vs;
            Activate();
            Focus();
            SetForegroundWindow(Handle);
        }
        catch { }
    }

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    protected override void OnPaintBackground(PaintEventArgs e)
    {
        // Todo se pinta en OnPaint (sin parpadeo).
    }

    private float ScaleX => _frozen.Width / (float)Math.Max(1, ClientSize.Width);
    private float ScaleY => _frozen.Height / (float)Math.Max(1, ClientSize.Height);
    private RectangleF ViewImageRect => new RectangleF(0, 0, _frozen.Width / ScaleX, _frozen.Height / ScaleY);

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.InterpolationMode = InterpolationMode.NearestNeighbor;
        g.PixelOffsetMode = PixelOffsetMode.Half;

        // 1) Pantalla congelada oscurecida.
        g.DrawImage(_dimmed, ClientRectangle, new Rectangle(0, 0, _dimmed.Width, _dimmed.Height), GraphicsUnit.Pixel);

        // 2) Selección actual sin oscurecer.
        Rectangle sel = GetSelection();
        if (sel.Width > 0 && sel.Height > 0)
        {
            var src = ClientToBitmap(sel);
            g.DrawImage(_frozen, sel, src, GraphicsUnit.Pixel);
            using var border = new Pen(Color.FromArgb(0, 153, 255), 2f);
            g.DrawRectangle(border, sel.X, sel.Y, Math.Max(1, sel.Width - 1), Math.Max(1, sel.Height - 1));
            using var handle = new SolidBrush(Color.White);
            foreach (var p in new[]
                     {
                         new Point(sel.Left, sel.Top), new Point(sel.Right, sel.Top),
                         new Point(sel.Left, sel.Bottom), new Point(sel.Right, sel.Bottom)
                     })
                g.FillRectangle(handle, p.X - 3, p.Y - 3, 6, 6);
        }

        // 3) Lupa con zoom y color del píxel (mientras no se esté arrastrando).
        if (_hasMouse && !_dragging)
            DrawMagnifier(g, _lastMouse);

        // 4) Tamaño de la selección mientras se arrastra.
        if (_dragging && sel.Width > 0 && sel.Height > 0)
        {
            var bmpRect = ClientToBitmap(sel);
            string sizeText = $"{bmpRect.Width} × {bmpRect.Height}";
            var textSize = TextRenderer.MeasureText(g, sizeText, _sizeFont, new Size(400, 100), TextFormatFlags.NoPadding);
            int bw = textSize.Width + 14;
            int bh = textSize.Height + 8;
            int bx = Math.Clamp(sel.X, 4, Math.Max(4, ClientSize.Width - bw - 4));
            int by = sel.Y - bh - 6;
            if (by < 4) by = Math.Min(ClientSize.Height - bh - 4, sel.Y + 6);
            var box = new Rectangle(bx, by, bw, bh);
            using (var path = RoundedRect(box, 5))
            using (var fill = new SolidBrush(Color.FromArgb(225, 24, 24, 24)))
                g.FillPath(fill, path);
            TextRenderer.DrawText(g, sizeText, _sizeFont, box, Color.White,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
        }

        // 5) Cartel de ayuda arriba al centro.
        var hintSize = TextRenderer.MeasureText(g, _hintText, _hintFont, new Size(900, 100), TextFormatFlags.NoPadding);
        var hintBox = new Rectangle(
            Math.Max(8, (ClientSize.Width - hintSize.Width - 28) / 2), 18,
            hintSize.Width + 28, hintSize.Height + 14);
        using (var path = RoundedRect(hintBox, 10))
        using (var fill = new SolidBrush(Color.FromArgb(220, 20, 20, 20)))
            g.FillPath(fill, path);
        TextRenderer.DrawText(g, _hintText, _hintFont, hintBox, Color.White,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
    }

    private void DrawMagnifier(Graphics g, Point mouse)
    {
        const int loupeSize = 121;
        const int zoom = 6;
        const int pixels = 21; // 21x21 píxeles de la imagen, ampliados 6x (126) recortados a 121
        int cx = Math.Clamp((int)Math.Round(mouse.X * ScaleX), 0, _frozen.Width - 1);
        int cy = Math.Clamp((int)Math.Round(mouse.Y * ScaleY), 0, _frozen.Height - 1);

        int srcX = cx - pixels / 2;
        int srcY = cy - pixels / 2;
        int drawSize = pixels * zoom;

        int lx = mouse.X + 26;
        int ly = mouse.Y + 26;
        if (lx + loupeSize + 8 > ClientSize.Width) lx = mouse.X - loupeSize - 26;
        if (ly + loupeSize + 42 + 8 > ClientSize.Height) ly = mouse.Y - loupeSize - 42 - 26;
        lx = Math.Clamp(lx, 6, Math.Max(6, ClientSize.Width - loupeSize - 6));
        ly = Math.Clamp(ly, 6, Math.Max(6, ClientSize.Height - loupeSize - 42 - 6));

        var loupeRect = new Rectangle(lx, ly, loupeSize, loupeSize);
        var sampleRect = new RectangleF(lx, ly, drawSize, drawSize);
        // El rectángulo fuente puede salirse de la imagen: se rellena con negro lo que falte.
        using (var fill = new SolidBrush(Color.FromArgb(30, 30, 30)))
            g.FillRectangle(fill, loupeRect);
        g.SetClip(loupeRect);
        g.DrawImage(_frozen, sampleRect, new RectangleF(srcX, srcY, pixels, pixels), GraphicsUnit.Pixel);
        g.ResetClip();

        // Cruz central y marca del píxel central.
        using (var cross = new Pen(Color.FromArgb(200, 255, 255, 255), 1f))
        {
            int midX = lx + loupeSize / 2;
            int midY = ly + loupeSize / 2;
            g.DrawLine(cross, midX, ly, midX, ly + loupeSize);
            g.DrawLine(cross, lx, midY, lx + loupeSize, midY);
        }
        using (var outline = new Pen(Color.FromArgb(0, 153, 255), 1.5f))
            g.DrawRectangle(outline, loupeRect.X, loupeRect.Y, loupeRect.Width - 1, loupeRect.Height - 1);

        // Muestra de color y código hexadecimal debajo de la lupa.
        Color pixel = (_frozen.Width > 0 && _frozen.Height > 0) ? _frozen.GetPixel(cx, cy) : Color.Black;
        var infoRect = new Rectangle(lx, ly + loupeSize + 2, loupeSize, 36);
        using (var bg = new SolidBrush(Color.FromArgb(220, 20, 20, 20)))
            g.FillRectangle(bg, infoRect);
        using (var swatch = new SolidBrush(pixel))
            g.FillRectangle(swatch, infoRect.X + 6, infoRect.Y + 8, 20, 20);
        using (var swatchBorder = new Pen(Color.FromArgb(180, 180, 180), 1f))
            g.DrawRectangle(swatchBorder, infoRect.X + 6, infoRect.Y + 8, 20, 20);
        string hex = $"#{pixel.R:X2}{pixel.G:X2}{pixel.B:X2}";
        TextRenderer.DrawText(g, hex, _hexFont,
            new Rectangle(infoRect.X + 32, infoRect.Y, loupeSize - 34, infoRect.Height),
            Color.White, TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.NoPadding);
    }

    private Rectangle GetSelection()
    {
        if (!_dragging) return Rectangle.Empty;
        int x = Math.Min(_start.X, _current.X);
        int y = Math.Min(_start.Y, _current.Y);
        int w = Math.Abs(_current.X - _start.X);
        int h = Math.Abs(_current.Y - _start.Y);
        return new Rectangle(x, y, w, h);
    }

    private Rectangle ClientToBitmap(Rectangle client)
    {
        int x = (int)Math.Round(client.X * ScaleX);
        int y = (int)Math.Round(client.Y * ScaleY);
        int w = (int)Math.Round(client.Width * ScaleX);
        int h = (int)Math.Round(client.Height * ScaleY);
        var r = new Rectangle(x, y, w, h);
        r.Intersect(new Rectangle(0, 0, _frozen.Width, _frozen.Height));
        return r;
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button == MouseButtons.Right)
        {
            DialogResult = DialogResult.Cancel;
            Close();
            return;
        }
        if (e.Button != MouseButtons.Left) return;
        _dragging = true;
        _start = _current = ClampPoint(e.Location);
        _hasMouse = true;
        _lastMouse = e.Location;
        Capture = true;
        Invalidate();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        _hasMouse = true;
        _lastMouse = e.Location;
        if (_dragging)
        {
            _current = ClampPoint(e.Location);
            Invalidate();
        }
        else if (!_dragging)
        {
            // Solo se repinta la zona de la lupa si se mueve el mouse.
            Invalidate();
        }
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (!_dragging || e.Button != MouseButtons.Left) return;
        Rectangle sel = GetSelection();
        _dragging = false;
        Capture = false;

        // (la selección se calcula antes de apagar _dragging: GetSelection la necesita)
        if (sel.Width < 5 || sel.Height < 5)
        {
            // Clic sin arrastre: se descarta y se espera otra selección.
            _start = _current = ClampPoint(e.Location);
            Invalidate();
            return;
        }

        var bmpRect = ClientToBitmap(sel);
        if (bmpRect.Width < 1 || bmpRect.Height < 1)
        {
            Invalidate();
            return;
        }
        SelectedBitmapRect = bmpRect;
        DialogResult = DialogResult.OK;
        Close();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.KeyCode == Keys.Escape)
        {
            DialogResult = DialogResult.Cancel;
            Close();
        }
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        base.OnFormClosed(e);
        _hintFont.Dispose();
        _sizeFont.Dispose();
        _hexFont.Dispose();
        _dimmed.Dispose();
    }

    private Point ClampPoint(Point p)
    {
        return new Point(
            Math.Clamp(p.X, 0, Math.Max(0, ClientSize.Width)),
            Math.Clamp(p.Y, 0, Math.Max(0, ClientSize.Height)));
    }

    private static GraphicsPath RoundedRect(Rectangle bounds, int radius)
    {
        int d = radius * 2;
        var path = new GraphicsPath();
        path.AddArc(bounds.X, bounds.Y, d, d, 180, 90);
        path.AddArc(bounds.Right - d, bounds.Y, d, d, 270, 90);
        path.AddArc(bounds.Right - d, bounds.Bottom - d, d, d, 0, 90);
        path.AddArc(bounds.X, bounds.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }
}
