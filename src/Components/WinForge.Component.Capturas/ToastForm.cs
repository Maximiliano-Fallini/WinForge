using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Windows.Forms;

namespace WinForge.Component.Capturas;

/// <summary>
/// Aviso chico abajo a la derecha después de capturar: miniatura, resultado y,
/// si se guardó, clic para abrir la imagen. No roba foco.
/// </summary>
internal sealed class ToastForm : Form
{
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_NOACTIVATE = 0x08000000;

    private readonly Bitmap? _thumbnail;
    private readonly string? _openPath;
    private readonly System.Windows.Forms.Timer _closeTimer;
    private readonly Font _titleFont = new("Segoe UI Semibold", 10.5f, FontStyle.Regular, GraphicsUnit.Point);
    private readonly Font _detailFont = new("Segoe UI", 9f, FontStyle.Regular, GraphicsUnit.Point);
    private readonly Font _hintFont = new("Segoe UI", 8.25f, FontStyle.Regular, GraphicsUnit.Point);

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE;
            return cp;
        }
    }

    public ToastForm(Bitmap? thumbnail, string title, string detail, string? openPath, string? openHint)
    {
        _thumbnail = thumbnail;
        _openPath = openPath;

        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        AutoScaleMode = AutoScaleMode.None;
        BackColor = Color.FromArgb(32, 33, 36);
        DoubleBuffered = true;
        Text = "WinForgeCapturasToast";
        Width = 390;
        Height = 108;

        int textLeft = 18;
        if (_thumbnail != null)
        {
            var pic = new PictureBox
            {
                Image = _thumbnail, SizeMode = PictureBoxSizeMode.Zoom, BackColor = Color.FromArgb(20, 20, 20),
                Location = new Point(14, 14), Size = new Size(124, 80), Cursor = openPath != null ? Cursors.Hand : Cursors.Default
            };
            if (openPath != null) pic.Click += (_, _) => OpenAndClose();
            Controls.Add(pic);
            textLeft = 152;
        }

        int textWidth = Width - textLeft - 14;
        var titleLabel = new Label
        {
            Text = title, Font = _titleFont, ForeColor = Color.White, AutoEllipsis = true,
            Location = new Point(textLeft, 16), Size = new Size(textWidth, 24), BackColor = Color.Transparent
        };
        var detailLabel = new Label
        {
            Text = detail, Font = _detailFont, ForeColor = Color.FromArgb(190, 192, 198), AutoEllipsis = true,
            Location = new Point(textLeft, 42), Size = new Size(textWidth, 36), BackColor = Color.Transparent
        };
        Controls.Add(titleLabel);
        Controls.Add(detailLabel);

        if (!string.IsNullOrWhiteSpace(openHint))
        {
            var hintLabel = new Label
            {
                Text = openHint, Font = _hintFont, ForeColor = Color.FromArgb(130, 170, 220), AutoEllipsis = true,
                Location = new Point(textLeft, 78), Size = new Size(textWidth, 18), BackColor = Color.Transparent
            };
            Controls.Add(hintLabel);
        }

        if (openPath != null)
        {
            Cursor = Cursors.Hand;
            foreach (Control c in Controls) c.Click += (_, _) => OpenAndClose();
        }
        Click += (_, _) => { if (_openPath != null) OpenAndClose(); };

        _closeTimer = new System.Windows.Forms.Timer { Interval = openPath != null ? 4200 : 3200 };
        _closeTimer.Tick += (_, _) => { _closeTimer.Stop(); Close(); };
        Shown += (_, _) =>
        {
            ApplyRoundedRegion();
            PositionOnScreen();
            _closeTimer.Start();
        };
        Resize += (_, _) => ApplyRoundedRegion();
    }

    private void PositionOnScreen()
    {
        var wa = Screen.FromPoint(Cursor.Position).WorkingArea;
        int x = wa.Right - Width - 16;
        int y = wa.Bottom - Height - 16;
        Location = new Point(Math.Max(wa.Left, x), Math.Max(wa.Top, y));
    }

    private void ApplyRoundedRegion()
    {
        using var path = new GraphicsPath();
        int r = 12;
        int d = r * 2;
        path.AddArc(0, 0, d, d, 180, 90);
        path.AddArc(Width - d, 0, d, d, 270, 90);
        path.AddArc(Width - d, Height - d, d, d, 0, 90);
        path.AddArc(0, Height - d, d, d, 90, 90);
        path.CloseFigure();
        Region = new Region(path);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        using var pen = new Pen(Color.FromArgb(70, 72, 78), 1f);
        using var path = new GraphicsPath();
        int r = 12;
        int d = r * 2;
        path.AddArc(0, 0, d - 1, d - 1, 180, 90);
        path.AddArc(Width - d, 0, d - 1, d - 1, 270, 90);
        path.AddArc(Width - d, Height - d, d - 1, d - 1, 0, 90);
        path.AddArc(0, Height - d, d - 1, d - 1, 90, 90);
        path.CloseFigure();
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        e.Graphics.DrawPath(pen, path);
    }

    private void OpenAndClose()
    {
        if (_openPath == null) return;
        try
        {
            if (File.Exists(_openPath))
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(_openPath) { UseShellExecute = true });
        }
        catch { }
        Close();
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        _closeTimer.Stop();
        _closeTimer.Dispose();
        _thumbnail?.Dispose();
        _titleFont.Dispose();
        _detailFont.Dispose();
        _hintFont.Dispose();
        base.OnFormClosed(e);
    }
}
