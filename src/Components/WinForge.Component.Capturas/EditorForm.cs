using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using WHPO.Core.Services.Interfaces;

namespace WinForge.Component.Capturas;

/// <summary>
/// Editor de capturas estilo Lightshot: lápiz, marcador, línea, flecha, rectángulo,
/// texto y pixelado, con deshacer/rehacer, copiar y guardar (con formato y calidad).
/// </summary>
internal sealed class EditorForm : Form
{
    private enum ToolKind { Pen, Marker, Line, Arrow, Rectangle, Text, Pixelate }

    private sealed class AnnotationOp
    {
        public ToolKind Tool;
        public Color Color;
        public float Thickness;
        public List<PointF> Points = new();
        public PointF Start;
        public PointF End;
        public string? Text;
        public float FontSize;
    }

    private sealed class CaptureCanvas : Panel
    {
        public CaptureCanvas()
        {
            DoubleBuffered = true;
            ResizeRedraw = true;
            SetStyle(ControlStyles.Selectable, true);
        }
    }

    // Paleta fija de tinta del editor (no depende del tema de la app).
    private static readonly Color[] Palette =
    {
        Color.FromArgb(255, 59, 48),    // rojo (por defecto, como Lightshot)
        Color.FromArgb(255, 149, 0),    // naranja
        Color.FromArgb(255, 204, 0),    // amarillo
        Color.FromArgb(52, 199, 89),    // verde
        Color.FromArgb(50, 173, 230),   // celeste
        Color.FromArgb(0, 122, 255),    // azul
        Color.FromArgb(175, 82, 222),   // violeta
        Color.FromArgb(255, 45, 85),    // magenta
        Color.White,
        Color.Black
    };

    private static readonly Color ChromeBg = Color.FromArgb(37, 37, 38);
    private static readonly Color CanvasBg = Color.FromArgb(24, 24, 24);
    private static readonly Color ButtonBg = Color.FromArgb(52, 52, 56);
    private static readonly Color ButtonHover = Color.FromArgb(72, 72, 78);
    private static readonly Color AccentColor = Color.FromArgb(0, 120, 212);
    private static readonly Color TextColor = Color.FromArgb(240, 240, 240);
    private static readonly Color SecondaryColor = Color.FromArgb(170, 170, 176);
    private static readonly Color BorderColor = Color.FromArgb(62, 62, 66);
    private static readonly Color SuccessColor = Color.FromArgb(140, 220, 150);
    private static readonly Color ErrorColor = Color.FromArgb(255, 123, 114);

    private const int ModAlt = 0x1;
    private const int ModCtrl = 0x2;
    private const int ModShift = 0x4;
    private const int ModWin = 0x8;

    private readonly ISettingsService _settings;
    private readonly ILoggingService _log;
    private readonly Bitmap _baseBitmap;
    private Bitmap _rendered;
    private readonly List<AnnotationOp> _ops = new();
    private readonly Stack<AnnotationOp> _redo = new();

    private readonly CaptureCanvas _canvas;
    private readonly Label _statusLabel;
    private readonly ToolTip _tip = new();
    private readonly List<(Button Button, ToolKind Tool)> _toolButtons = new();
    private readonly List<(Button Button, Color Color)> _swatches = new();
    private readonly List<(Button Button, float Value)> _thicknessButtons = new();
    private Button? _customColorButton;
    private Button _undoButton = null!;
    private Button _redoButton = null!;
    private Button _clearButton = null!;
    private System.Windows.Forms.Timer? _statusTimer;

    private ToolKind _tool = ToolKind.Pen;
    private Color _color = Palette[0];
    private Color _customColor = Palette[0];
    private bool _customColorActive;
    private float _thickness = 4f;

    private AnnotationOp? _current;
    private bool _drawing;

    private TextBox? _textBox;
    private PointF _textImageStart;
    private Color _textColor = Palette[0];
    private float _textFontSize = 24f;
    private bool _committingText;

    private readonly Font _uiFont = new("Segoe UI", 9f, FontStyle.Regular, GraphicsUnit.Point);
    private readonly Font _uiBoldFont = new("Segoe UI Semibold", 9f, FontStyle.Regular, GraphicsUnit.Point);
    private readonly Font _symbolFont = new("Segoe UI Symbol", 12f, FontStyle.Regular, GraphicsUnit.Point);

    public EditorForm(Bitmap image, CapturasConfig cfg, ISettingsService settings, ILoggingService log, bool alreadyCopied)
    {
        _baseBitmap = image;
        _settings = settings;
        _log = log;
        _rendered = CloneBitmap(image);

        Text = Bridge.T("Captura") + $" — {image.Width} × {image.Height}";
        FormBorderStyle = FormBorderStyle.Sizable;
        StartPosition = FormStartPosition.Manual;
        BackColor = CanvasBg;
        ForeColor = TextColor;
        KeyPreview = true;
        MinimumSize = new Size(820, 480);
        AutoScaleMode = AutoScaleMode.None;
        try
        {
            var wa = Screen.FromPoint(Cursor.Position).WorkingArea;
            int w = Math.Clamp(Math.Max(900, image.Width + 120), 820, (int)(wa.Width * 0.92));
            int h = Math.Clamp(Math.Max(600, image.Height + 200), 480, (int)(wa.Height * 0.92));
            Size = new Size(w, h);
            Location = new Point(wa.Left + (wa.Width - w) / 2, wa.Top + (wa.Height - h) / 2);
        }
        catch
        {
            Size = new Size(1000, 680);
            StartPosition = FormStartPosition.CenterScreen;
        }

        _canvas = new CaptureCanvas { Dock = DockStyle.Fill, BackColor = CanvasBg, Margin = Padding.Empty };
        _canvas.Paint += Canvas_Paint;
        _canvas.MouseDown += Canvas_MouseDown;
        _canvas.MouseMove += Canvas_MouseMove;
        _canvas.MouseUp += Canvas_MouseUp;
        _canvas.Resize += (_, _) => { if (_textBox != null) CommitText(false); _canvas.Invalidate(); };

        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, BackColor = CanvasBg, Margin = Padding.Empty, Padding = Padding.Empty
        };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 54));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 46));
        root.Controls.Add(BuildTopBar(), 0, 0);
        root.Controls.Add(_canvas, 0, 1);
        _statusLabel = new Label
        {
            Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleRight, AutoEllipsis = true,
            ForeColor = SecondaryColor, Font = _uiFont, Padding = new Padding(8, 0, 10, 0), Text = ""
        };
        root.Controls.Add(BuildBottomBar(), 0, 2);
        Controls.Add(root);

        UpdateToolButtons();
        UpdateColorSelection();
        UpdateThicknessButtons();
        UpdateHistoryButtons();

        if (alreadyCopied) SetStatus(Bridge.T("Copiada al portapapeles"));
    }

    private Panel BuildTopBar()
    {
        var top = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, BackColor = ChromeBg, Padding = new Padding(8, 7, 8, 7), Margin = Padding.Empty
        };
        top.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        top.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

        var left = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.LeftToRight, WrapContents = false, AutoSize = false, BackColor = ChromeBg, Margin = Padding.Empty };
        Button ToolButton(string glyph, ToolKind? tool, string tip, bool isAction = false)
        {
            var b = new Button
            {
                Text = glyph, Size = new Size(36, 34), FlatStyle = FlatStyle.Flat, BackColor = ButtonBg, ForeColor = TextColor,
                Font = _symbolFont, Margin = new Padding(2, 0, 2, 0), TabStop = false, Cursor = Cursors.Hand, UseVisualStyleBackColor = false
            };
            b.FlatAppearance.BorderSize = 0;
            b.FlatAppearance.MouseOverBackColor = ButtonHover;
            b.FlatAppearance.MouseDownBackColor = AccentColor;
            b.MouseEnter += (_, _) => { if (tool == null || tool != _tool) b.BackColor = ButtonHover; };
            b.MouseLeave += (_, _) => UpdateToolButtons();
            _tip.SetToolTip(b, Bridge.T(tip));
            if (tool.HasValue)
            {
                var t = tool.Value;
                _toolButtons.Add((b, t));
                b.Click += (_, _) => SetTool(t);
            }
            left.Controls.Add(b);
            return b;
        }

        ToolButton("✎", ToolKind.Pen, "Lápiz");
        ToolButton("▬", ToolKind.Marker, "Marcador");
        ToolButton("╱", ToolKind.Line, "Línea");
        ToolButton("↗", ToolKind.Arrow, "Flecha");
        ToolButton("□", ToolKind.Rectangle, "Rectángulo");
        ToolButton("T", ToolKind.Text, "Texto");
        ToolButton("▦", ToolKind.Pixelate, "Pixelado");
        left.Controls.Add(new Panel { Width = 1, Height = 24, BackColor = BorderColor, Margin = new Padding(6, 5, 6, 5) });
        _undoButton = ToolButton("↶", null, "Deshacer", true);
        _redoButton = ToolButton("↷", null, "Rehacer", true);
        _clearButton = ToolButton("✕", null, "Borrar marcas", true);
        _undoButton.Click += (_, _) => { CommitText(false); Undo(); };
        _redoButton.Click += (_, _) => { CommitText(false); Redo(); };
        _clearButton.Click += (_, _) => { CommitText(false); ClearOps(); };

        var right = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.LeftToRight, WrapContents = false, AutoSize = true, BackColor = ChromeBg, Margin = Padding.Empty };
        Button ActionButton(string text, Action onClick)
        {
            var b = new Button
            {
                Text = Bridge.T(text), AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, MinimumSize = new Size(64, 34),
                FlatStyle = FlatStyle.Flat, BackColor = ButtonBg, ForeColor = TextColor, Font = _uiBoldFont,
                Padding = new Padding(10, 0, 10, 0), Margin = new Padding(4, 0, 0, 0), TabStop = false, Cursor = Cursors.Hand, UseVisualStyleBackColor = false
            };
            b.FlatAppearance.BorderSize = 0;
            b.FlatAppearance.MouseOverBackColor = ButtonHover;
            b.FlatAppearance.MouseDownBackColor = AccentColor;
            b.Click += (_, _) => onClick();
            right.Controls.Add(b);
            return b;
        }
        var copy = ActionButton("Copiar", CopyImage);
        copy.BackColor = AccentColor;
        copy.FlatAppearance.MouseOverBackColor = Color.FromArgb(25, 135, 225);
        ActionButton("Guardar", SaveQuick);
        ActionButton("Guardar como", SaveAs);
        ActionButton("Cerrar", Close);

        top.Controls.Add(left, 0, 0);
        top.Controls.Add(right, 1, 0);
        return top;
    }

    private Panel BuildBottomBar()
    {
        var bottom = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, BackColor = ChromeBg, Padding = new Padding(10, 8, 8, 8), Margin = Padding.Empty
        };
        bottom.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        bottom.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

        var left = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.LeftToRight, WrapContents = false, AutoSize = true, BackColor = ChromeBg, Margin = Padding.Empty };
        foreach (var c in Palette)
        {
            var col = c;
            var b = new Button
            {
                Width = 22, Height = 22, BackColor = col, FlatStyle = FlatStyle.Flat, Margin = new Padding(2, 2, 2, 2), TabStop = false,
                Cursor = Cursors.Hand, UseVisualStyleBackColor = false, Text = ""
            };
            b.FlatAppearance.BorderSize = 2;
            b.FlatAppearance.BorderColor = BorderColor;
            b.Click += (_, _) => { _customColorActive = false; _color = col; UpdateColorSelection(); };
            _swatches.Add((b, col));
            left.Controls.Add(b);
        }

        _customColorButton = new Button
        {
            Width = 26, Height = 22, BackColor = ButtonBg, ForeColor = TextColor, FlatStyle = FlatStyle.Flat,
            Font = _uiFont, Text = "…", Margin = new Padding(4, 2, 2, 2), TabStop = false, Cursor = Cursors.Hand, UseVisualStyleBackColor = false
        };
        _customColorButton.FlatAppearance.BorderSize = 2;
        _customColorButton.FlatAppearance.BorderColor = BorderColor;
        _customColorButton.Click += (_, _) => PickCustomColor();
        _tip.SetToolTip(_customColorButton, Bridge.T("Color personalizado"));
        left.Controls.Add(_customColorButton);
        left.Controls.Add(new Panel { Width = 1, Height = 22, BackColor = BorderColor, Margin = new Padding(8, 3, 8, 3) });

        var thicknessLabel = new Label { Text = Bridge.T("Grosor"), ForeColor = SecondaryColor, Font = _uiFont, AutoSize = true, Margin = new Padding(0, 4, 4, 0) };
        left.Controls.Add(thicknessLabel);
        foreach (var (name, value) in new[] { ("Fino", 2f), ("Medio", 4f), ("Grueso", 7f) })
        {
            float v = value;
            var b = new Button
            {
                Text = Bridge.T(name), Height = 26, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, MinimumSize = new Size(52, 26),
                FlatStyle = FlatStyle.Flat, BackColor = ButtonBg, ForeColor = TextColor, Font = _uiFont,
                Margin = new Padding(2, 1, 2, 1), Padding = new Padding(4, 0, 4, 0), TabStop = false, Cursor = Cursors.Hand, UseVisualStyleBackColor = false
            };
            b.FlatAppearance.BorderSize = 0;
            b.FlatAppearance.MouseOverBackColor = ButtonHover;
            b.Click += (_, _) => { _thickness = v; UpdateThicknessButtons(); };
            _thicknessButtons.Add((b, v));
            left.Controls.Add(b);
        }

        bottom.Controls.Add(left, 0, 0);
        bottom.Controls.Add(_statusLabel, 1, 0);
        return bottom;
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        try
        {
            int dark = 1;
            DwmSetWindowAttribute(Handle, 20, ref dark, sizeof(int));
            DwmSetWindowAttribute(Handle, 19, ref dark, sizeof(int));
        }
        catch { }
        _canvas.Focus();
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    // ===== Herramientas =====

    private void SetTool(ToolKind tool)
    {
        CommitText(false);
        _tool = tool;
        _canvas.Cursor = tool == ToolKind.Text ? Cursors.IBeam : Cursors.Cross;
        UpdateToolButtons();
        _canvas.Focus();
    }

    private void UpdateToolButtons()
    {
        foreach (var (button, tool) in _toolButtons)
        {
            bool active = tool == _tool;
            button.BackColor = active ? AccentColor : ButtonBg;
            button.FlatAppearance.MouseOverBackColor = active ? AccentColor : ButtonHover;
        }
    }

    private void UpdateColorSelection()
    {
        foreach (var (button, color) in _swatches)
        {
            bool active = !_customColorActive && color.ToArgb() == _color.ToArgb();
            button.FlatAppearance.BorderColor = active ? Color.White : BorderColor;
        }
        if (_customColorButton != null)
        {
            _customColorButton.BackColor = _customColorActive ? _customColor : ButtonBg;
            _customColorButton.ForeColor = _customColorActive ? ContrastText(_customColor) : TextColor;
            _customColorButton.FlatAppearance.BorderColor = _customColorActive ? Color.White : BorderColor;
        }
    }

    private void UpdateThicknessButtons()
    {
        foreach (var (button, value) in _thicknessButtons)
        {
            bool active = Math.Abs(value - _thickness) < 0.01f;
            button.BackColor = active ? AccentColor : ButtonBg;
            button.FlatAppearance.MouseOverBackColor = active ? AccentColor : ButtonHover;
        }
    }

    private void UpdateHistoryButtons()
    {
        _undoButton.Enabled = _ops.Count > 0;
        _redoButton.Enabled = _redo.Count > 0;
        _clearButton.Enabled = _ops.Count > 0;
        _undoButton.ForeColor = _undoButton.Enabled ? TextColor : Color.FromArgb(100, 100, 106);
        _redoButton.ForeColor = _redoButton.Enabled ? TextColor : Color.FromArgb(100, 100, 106);
        _clearButton.ForeColor = _clearButton.Enabled ? TextColor : Color.FromArgb(100, 100, 106);
    }

    private void PickCustomColor()
    {
        CommitText(false);
        using var dlg = new ColorDialog
        {
            FullOpen = true, AnyColor = true, Color = _customColorActive ? _customColor : _color
        };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        _customColor = dlg.Color;
        _customColorActive = true;
        _color = dlg.Color;
        UpdateColorSelection();
    }

    // ===== Lienzo =====

    private (RectangleF Dest, float Scale, PointF Offset) GetView()
    {
        int cw = Math.Max(1, _canvas.ClientSize.Width);
        int ch = Math.Max(1, _canvas.ClientSize.Height);
        float scale = Math.Min(1f, Math.Min((cw - 28f) / _baseBitmap.Width, (ch - 28f) / _baseBitmap.Height));
        if (scale <= 0.01f) scale = 0.01f;
        float w = _baseBitmap.Width * scale;
        float h = _baseBitmap.Height * scale;
        float x = (cw - w) / 2f;
        float y = (ch - h) / 2f;
        return (new RectangleF(x, y, w, h), scale, new PointF(x, y));
    }

    private PointF ViewToImage(Point viewPoint)
    {
        var (_, scale, offset) = GetView();
        float x = Math.Clamp((viewPoint.X - offset.X) / scale, 0, _baseBitmap.Width);
        float y = Math.Clamp((viewPoint.Y - offset.Y) / scale, 0, _baseBitmap.Height);
        return new PointF(x, y);
    }

    private void Canvas_Paint(object? sender, PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(CanvasBg);
        var (dest, scale, offset) = GetView();
        using (var shadow = new SolidBrush(Color.FromArgb(90, 0, 0, 0)))
            g.FillRectangle(shadow, dest.X + 6, dest.Y + 6, dest.Width, dest.Height);

        g.InterpolationMode = scale < 1f ? InterpolationMode.HighQualityBicubic : InterpolationMode.NearestNeighbor;
        g.PixelOffsetMode = PixelOffsetMode.Half;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.DrawImage(_rendered, dest);
        using (var border = new Pen(BorderColor, 1f))
            g.DrawRectangle(border, dest.X - 1, dest.Y - 1, dest.Width + 1, dest.Height + 1);

        if (_current != null) DrawOp(g, _current, scale, offset, preview: true);
    }

    private void Canvas_MouseDown(object? sender, MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Left) return;
        if (_textBox != null) CommitText(false);
        _canvas.Focus();

        var (dest, _, _) = GetView();
        if (!dest.Contains(e.Location)) return; // clic en el margen: no dibuja

        PointF p = ViewToImage(e.Location);
        if (_tool == ToolKind.Text)
        {
            BeginText(p);
            return;
        }

        _drawing = true;
        _current = new AnnotationOp
        {
            Tool = _tool, Color = _color, Thickness = _thickness, Start = p, End = p
        };
        _current.Points.Add(p);
        _canvas.Capture = true;
        _canvas.Invalidate();
    }

    private void Canvas_MouseMove(object? sender, MouseEventArgs e)
    {
        if (!_drawing || _current == null) return;
        PointF p = ViewToImage(e.Location);
        if (_current.Tool is ToolKind.Pen or ToolKind.Marker)
        {
            var last = _current.Points[^1];
            float dx = p.X - last.X, dy = p.Y - last.Y;
            if (dx * dx + dy * dy >= 1.2f) _current.Points.Add(p);
        }
        _current.End = p;
        _canvas.Invalidate();
    }

    private void Canvas_MouseUp(object? sender, MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Left) return;
        if (!_drawing || _current == null) return;
        _drawing = false;
        _canvas.Capture = false;
        PointF p = ViewToImage(e.Location);
        var op = _current;
        _current = null;
        op.End = p;
        if (op.Tool is ToolKind.Pen or ToolKind.Marker)
        {
            if (op.Points.Count == 0) op.Points.Add(op.Start);
        }

        if (op.Tool == ToolKind.Rectangle || op.Tool == ToolKind.Pixelate)
        {
            float w = Math.Abs(op.End.X - op.Start.X), h = Math.Abs(op.End.Y - op.Start.Y);
            if (w < 3 || h < 3) { _canvas.Invalidate(); return; }
        }
        else if (op.Tool is ToolKind.Line or ToolKind.Arrow)
        {
            float dx = op.End.X - op.Start.X, dy = op.End.Y - op.Start.Y;
            if (dx * dx + dy * dy < 9) { _canvas.Invalidate(); return; }
        }

        AddOp(op);
    }

    private void AddOp(AnnotationOp op)
    {
        _ops.Add(op);
        ApplyOp(_rendered, op);
        _redo.Clear();
        UpdateHistoryButtons();
        _canvas.Invalidate();
    }

    private void Undo()
    {
        if (_ops.Count == 0) return;
        var op = _ops[^1];
        _ops.RemoveAt(_ops.Count - 1);
        _redo.Push(op);
        RebuildRendered();
    }

    private void Redo()
    {
        if (_redo.Count == 0) return;
        var op = _redo.Pop();
        _ops.Add(op);
        ApplyOp(_rendered, op);
        UpdateHistoryButtons();
        _canvas.Invalidate();
    }

    private void ClearOps()
    {
        if (_ops.Count == 0) return;
        _ops.Clear();
        _redo.Clear();
        RebuildRendered();
    }

    private void RebuildRendered()
    {
        var old = _rendered;
        _rendered = CloneBitmap(_baseBitmap);
        foreach (var op in _ops) ApplyOp(_rendered, op);
        old.Dispose();
        UpdateHistoryButtons();
        _canvas.Invalidate();
    }

    private static Bitmap CloneBitmap(Bitmap source) =>
        source.Clone(new Rectangle(0, 0, source.Width, source.Height), PixelFormat.Format32bppArgb);

    // ===== Texto en línea =====

    private void BeginText(PointF imagePoint)
    {
        CommitText(false);
        _textImageStart = imagePoint;
        _textColor = _color;
        _textFontSize = 16f + _thickness * 2f;

        var (_, scale, offset) = GetView();
        float fontPx = Math.Max(9f, _textFontSize * scale);
        var box = new TextBox
        {
            BorderStyle = BorderStyle.FixedSingle,
            AutoSize = false,
            Multiline = false,
            Width = 260,
            Height = Math.Max(26, (int)Math.Ceiling(fontPx) + 12),
            Location = new Point((int)Math.Clamp(offset.X + imagePoint.X * scale, 0, Math.Max(0, _canvas.ClientSize.Width - 40)),
                                 (int)Math.Clamp(offset.Y + imagePoint.Y * scale, 0, Math.Max(0, _canvas.ClientSize.Height - 30))),
            Font = new Font("Segoe UI", fontPx, FontStyle.Bold, GraphicsUnit.Pixel),
            ForeColor = _textColor,
            BackColor = ContrastText(_textColor) == Color.Black ? Color.FromArgb(32, 32, 34) : Color.White,
            MaxLength = 200
        };
        box.KeyDown += TextBox_KeyDown;
        box.LostFocus += TextBox_LostFocus;
        _textBox = box;
        _canvas.Controls.Add(box);
        box.BringToFront();
        box.Focus();
    }

    private void TextBox_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.KeyCode == Keys.Enter)
        {
            e.Handled = true;
            e.SuppressKeyPress = true;
            CommitText(false);
        }
        else if (e.KeyCode == Keys.Escape)
        {
            e.Handled = true;
            e.SuppressKeyPress = true;
            CommitText(true);
        }
    }

    private void TextBox_LostFocus(object? sender, EventArgs e)
    {
        if (!_committingText) CommitText(false);
    }

    private void CommitText(bool cancel)
    {
        if (_textBox == null || _committingText) return;
        _committingText = true;
        var box = _textBox;
        _textBox = null;
        try
        {
            box.KeyDown -= TextBox_KeyDown;
            box.LostFocus -= TextBox_LostFocus;
            string text = box.Text ?? "";
            var font = box.Font;
            _canvas.Controls.Remove(box);
            box.Dispose();
            font.Dispose();
            if (!cancel && !string.IsNullOrWhiteSpace(text))
            {
                var op = new AnnotationOp
                {
                    Tool = ToolKind.Text, Color = _textColor, Thickness = _thickness,
                    Start = _textImageStart, End = _textImageStart, Text = text.TrimEnd(), FontSize = _textFontSize
                };
                AddOp(op);
            }
        }
        finally
        {
            _committingText = false;
        }
        _canvas.Focus();
        _canvas.Invalidate();
    }

    private static Color ContrastText(Color background)
    {
        double lum = 0.299 * background.R + 0.587 * background.G + 0.114 * background.B;
        return lum < 140 ? Color.White : Color.Black;
    }

    // ===== Dibujo de anotaciones =====

    private void ApplyOp(Bitmap target, AnnotationOp op)
    {
        if (op.Tool == ToolKind.Pixelate)
        {
            var r = NormalizedRect(op.Start, op.End);
            CaptureEngine.PixelateRegion(target, Rectangle.Round(r));
            return;
        }
        using var g = Graphics.FromImage(target);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        DrawOp(g, op, 1f, PointF.Empty, preview: false);
    }

    private void DrawOp(Graphics g, AnnotationOp op, float scale, PointF offset, bool preview)
    {
        PointF V(PointF p) => new(offset.X + p.X * scale, offset.Y + p.Y * scale);
        float th = Math.Max(1f, op.Thickness * scale);

        switch (op.Tool)
        {
            case ToolKind.Pen:
            case ToolKind.Marker:
            {
                bool marker = op.Tool == ToolKind.Marker;
                Color color = marker ? Color.FromArgb(105, op.Color.R, op.Color.G, op.Color.B) : op.Color;
                float width = marker ? th * 3.6f : th;
                if (op.Points.Count == 1)
                {
                    var c = V(op.Points[0]);
                    using var brush = new SolidBrush(color);
                    float r = Math.Max(1f, width / 2f);
                    g.FillEllipse(brush, c.X - r, c.Y - r, r * 2, r * 2);
                    return;
                }
                using var pen = new Pen(color, width)
                {
                    LineJoin = LineJoin.Round,
                    StartCap = LineCap.Round,
                    EndCap = LineCap.Round
                };
                var pts = new PointF[op.Points.Count];
                for (int i = 0; i < pts.Length; i++) pts[i] = V(op.Points[i]);
                g.DrawLines(pen, pts);
                break;
            }
            case ToolKind.Line:
            {
                using var pen = new Pen(op.Color, th) { StartCap = LineCap.Round, EndCap = LineCap.Round };
                g.DrawLine(pen, V(op.Start), V(op.End));
                break;
            }
            case ToolKind.Arrow:
                DrawArrow(g, V(op.Start), V(op.End), op.Color, th);
                break;
            case ToolKind.Rectangle:
            {
                var r = NormalizedRect(V(op.Start), V(op.End));
                using var pen = new Pen(op.Color, th);
                g.DrawRectangle(pen, r.X, r.Y, Math.Max(1f, r.Width), Math.Max(1f, r.Height));
                break;
            }
            case ToolKind.Pixelate when preview:
            {
                var r = NormalizedRect(V(op.Start), V(op.End));
                using var fill = new SolidBrush(Color.FromArgb(70, 255, 255, 255));
                g.FillRectangle(fill, r);
                using var pen = new Pen(Color.FromArgb(220, 255, 255, 255), 1.5f) { DashStyle = DashStyle.Dash };
                g.DrawRectangle(pen, r.X, r.Y, Math.Max(1f, r.Width), Math.Max(1f, r.Height));
                break;
            }
            case ToolKind.Text:
            {
                if (string.IsNullOrEmpty(op.Text)) break;
                float fontPx = Math.Max(6f, op.FontSize * scale);
                using var font = new Font("Segoe UI", fontPx, FontStyle.Bold, GraphicsUnit.Pixel);
                using var brush = new SolidBrush(op.Color);
                var pos = V(op.Start);
                g.DrawString(op.Text, font, brush, pos.X, pos.Y, StringFormat.GenericTypographic);
                break;
            }
        }
    }

    private static void DrawArrow(Graphics g, PointF start, PointF end, Color color, float thickness)
    {
        float dx = end.X - start.X, dy = end.Y - start.Y;
        float len = (float)Math.Sqrt(dx * dx + dy * dy);
        if (len < 0.5f) return;
        float ux = dx / len, uy = dy / len;
        float headLen = Math.Min(len * 0.85f, Math.Max(12f, thickness * 4.5f));
        float headWid = Math.Max(8f, thickness * 3.2f);
        float baseX = end.X - ux * headLen, baseY = end.Y - uy * headLen;

        using (var pen = new Pen(color, thickness) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
            g.DrawLine(pen, start, new PointF(baseX, baseY));
        using var brush = new SolidBrush(color);
        var left = new PointF(baseX - uy * headWid / 2f, baseY + ux * headWid / 2f);
        var right = new PointF(baseX + uy * headWid / 2f, baseY - ux * headWid / 2f);
        g.FillPolygon(brush, new[] { end, left, right });
    }

    private static RectangleF NormalizedRect(PointF a, PointF b) => new(
        Math.Min(a.X, b.X), Math.Min(a.Y, b.Y), Math.Abs(b.X - a.X), Math.Abs(b.Y - a.Y));

    // ===== Acciones =====

    private void CopyImage()
    {
        CommitText(false);
        if (CaptureEngine.TryCopyToClipboard(_rendered))
            SetStatus(Bridge.T("Copiada al portapapeles"));
        else
            SetStatus(Bridge.T("No se pudo copiar al portapapeles."), true);
    }

    private void SaveQuick()
    {
        CommitText(false);
        try
        {
            var cfg = CapturasConfig.Load(_settings);
            string path = CaptureEngine.SaveNewFile(_rendered, cfg);
            SetStatus(Bridge.T("Guardada en {0}", Path.GetFileName(path)));
        }
        catch (Exception ex)
        {
            _log.LogWarning($"Capturas: no se pudo guardar la captura: {ex.Message}");
            SetStatus(Bridge.T("No se pudo guardar: {0}", ex.Message), true);
            ShowError(Bridge.T("No se pudo guardar: {0}", ex.Message));
        }
    }

    private void SaveAs()
    {
        CommitText(false);
        var cfg = CapturasConfig.Load(_settings);
        using var dlg = new SaveFileDialog
        {
            Title = Bridge.T("Guardar captura"),
            Filter = $"{Bridge.T("Imagen PNG")} (*.png)|*.png|{Bridge.T("Imagen JPEG")} (*.jpg)|*.jpg|{Bridge.T("Imagen BMP")} (*.bmp)|*.bmp",
            FilterIndex = cfg.Format == "jpg" ? 2 : cfg.Format == "bmp" ? 3 : 1,
            FileName = $"Captura_{DateTime.Now:yyyy-MM-dd_HH-mm-ss}",
            AddExtension = true,
            OverwritePrompt = true
        };
        try
        {
            string dir = cfg.EffectiveSaveFolder;
            Directory.CreateDirectory(dir);
            dlg.InitialDirectory = dir;
        }
        catch { }
        if (dlg.ShowDialog(this) != DialogResult.OK) return;

        try
        {
            string format = CaptureEngine.FormatFromPath(dlg.FileName, cfg.Format);
            CaptureEngine.SaveBitmap(_rendered, dlg.FileName, format, cfg.JpegQuality);
            SetStatus(Bridge.T("Guardada en {0}", Path.GetFileName(dlg.FileName)));
        }
        catch (Exception ex)
        {
            _log.LogWarning($"Capturas: no se pudo guardar la captura: {ex.Message}");
            SetStatus(Bridge.T("No se pudo guardar: {0}", ex.Message), true);
            ShowError(Bridge.T("No se pudo guardar: {0}", ex.Message));
        }
    }

    private void ShowError(string message)
    {
        MessageBox.Show(this, message, Bridge.T("Captura"), MessageBoxButtons.OK, MessageBoxIcon.Error);
    }

    private void SetStatus(string text, bool error = false)
    {
        _statusLabel.Text = text;
        _statusLabel.ForeColor = error ? ErrorColor : SuccessColor;
        _statusTimer ??= new System.Windows.Forms.Timer { Interval = 3500 };
        _statusTimer.Stop();
        _statusTimer.Tick -= StatusTimer_Tick;
        _statusTimer.Tick += StatusTimer_Tick;
        _statusTimer.Start();
    }

    private void StatusTimer_Tick(object? sender, EventArgs e)
    {
        _statusTimer?.Stop();
        _statusLabel.Text = "";
        _statusLabel.ForeColor = SecondaryColor;
    }

    // ===== Teclado =====

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (_textBox != null)
        {
            base.OnKeyDown(e);
            return;
        }
        if (e.Control && e.Shift && e.KeyCode == Keys.S)
        {
            e.Handled = e.SuppressKeyPress = true;
            SaveAs();
            return;
        }
        if (e.Control && e.KeyCode == Keys.S)
        {
            e.Handled = e.SuppressKeyPress = true;
            SaveQuick();
            return;
        }
        if (e.Control && e.KeyCode == Keys.C)
        {
            e.Handled = e.SuppressKeyPress = true;
            CopyImage();
            return;
        }
        if (e.Control && e.KeyCode == Keys.Z)
        {
            e.Handled = e.SuppressKeyPress = true;
            Undo();
            return;
        }
        if (e.Control && (e.KeyCode == Keys.Y || (e.Shift && e.KeyCode == Keys.Z)))
        {
            e.Handled = e.SuppressKeyPress = true;
            Redo();
            return;
        }
        if (e.KeyCode == Keys.Escape)
        {
            e.Handled = e.SuppressKeyPress = true;
            Close();
            return;
        }
        base.OnKeyDown(e);
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        _statusTimer?.Stop();
        _statusTimer?.Dispose();
        _tip.Dispose();
        _baseBitmap.Dispose();
        _rendered.Dispose();
        _uiFont.Dispose();
        _uiBoldFont.Dispose();
        _symbolFont.Dispose();
        base.OnFormClosed(e);
    }
}
