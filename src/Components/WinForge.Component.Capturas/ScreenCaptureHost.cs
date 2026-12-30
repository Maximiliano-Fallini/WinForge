using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using WHPO.Core.Services.Interfaces;

namespace WinForge.Component.Capturas;

/// <summary>Estado de registro de los dos atajos globales (para la UI).</summary>
internal sealed class HotkeyStatus
{
    public bool Enabled { get; init; }
    public bool RegionOk { get; init; }
    public bool FullOk { get; init; }
    public int RegionVk { get; init; }
    public int RegionMods { get; init; }
    public int FullVk { get; init; }
    public int FullMods { get; init; }
}

/// <summary>
/// Vive en un hilo STA propio con bucle de mensajes: ventana oculta que recibe WM_HOTKEY,
/// registra los atajos globales con RegisterHotKey y abre el overlay y el editor.
/// La página de ajustes comparte esta misma instancia.
/// </summary>
internal sealed class ScreenCaptureHost
{
    private const int WM_HOTKEY = 0x0312;
    private const int WM_APP = 0x8000;
    private const int WM_APP_RELOAD = WM_APP + 1;
    private const int WM_APP_REGION = WM_APP + 2;
    private const int WM_APP_FULL = WM_APP + 3;
    private const int RegionHotkeyId = 0x6201;
    private const int FullHotkeyId = 0x6202;
    private const uint MOD_NOREPEAT = 0x4000;
    private const uint SMTO_ABORTIFHUNG = 0x0002;

    private static readonly object InstanceLock = new();
    private static ScreenCaptureHost? _instance;

    private readonly ISettingsService _settings;
    private readonly ILoggingService _log;
    private readonly object _startLock = new();
    private readonly ManualResetEventSlim _ready = new(false);

    private Thread? _thread;
    private volatile HotkeyWindow? _window;
    private volatile HotkeyStatus _status = new();
    private bool _regionRegistered;
    private bool _fullRegistered;
    private bool _busy;

    public event Action<HotkeyStatus>? StatusChanged;

    public HotkeyStatus Status => _status;

    private ScreenCaptureHost(ISettingsService settings, ILoggingService log)
    {
        _settings = settings;
        _log = log;
    }

    public static ScreenCaptureHost GetOrCreate(ISettingsService settings, ILoggingService log)
    {
        lock (InstanceLock)
        {
            return _instance ??= new ScreenCaptureHost(settings, log);
        }
    }

    /// <summary>Arranca el hilo del host (idempotente) y espera a que registre los atajos.</summary>
    public void EnsureStarted()
    {
        lock (_startLock)
        {
            if (_thread != null && _thread.IsAlive) return;
            _ready.Reset();
            _thread = new Thread(HostThreadMain)
            {
                IsBackground = true, Name = "WinForgeCapturas"
            };
            _thread.SetApartmentState(ApartmentState.STA);
            _thread.Start();
        }
        _ready.Wait(TimeSpan.FromSeconds(5));
    }

    private void HostThreadMain()
    {
        try
        {
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            Application.ThreadException += (_, e) => SafeLog($"Capturas: error no controlado: {e.Exception.Message}");
            var window = new HotkeyWindow(OnHotkey, OnAppMessage);
            window.EnsureHandle();
            _window = window;
            ApplyHotkeys();
            _ready.Set();
            Application.Run(new ApplicationContext());
        }
        catch (Exception ex)
        {
            SafeLog($"Capturas: no se pudo iniciar el hilo de atajos: {ex.Message}");
            _ready.Set();
        }
    }

    private sealed class HotkeyWindow : NativeWindow
    {
        private readonly Action<int> _onHotkey;
        private readonly Action<int> _onAppMessage;

        public HotkeyWindow(Action<int> onHotkey, Action<int> onAppMessage)
        {
            _onHotkey = onHotkey;
            _onAppMessage = onAppMessage;
        }

        public void EnsureHandle()
        {
            if (Handle != IntPtr.Zero) return;
            var cp = new CreateParams
            {
                Caption = "WinForgeCapturasHotkeys", X = -30000, Y = -30000, Width = 1, Height = 1, Style = 0, ExStyle = 0
            };
            CreateHandle(cp);
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_HOTKEY)
            {
                _onHotkey((int)m.WParam.ToInt64());
                return;
            }
            if (m.Msg >= WM_APP && m.Msg <= WM_APP + 8)
            {
                _onAppMessage(m.Msg);
                return;
            }
            base.WndProc(ref m);
        }
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool PostMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SendMessageTimeout(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam,
        uint flags, uint timeout, out IntPtr result);

    /// <summary>Re-registra los atajos y devuelve el estado ya aplicado (llamable desde la UI).</summary>
    public HotkeyStatus ReloadAndGetStatus(int timeoutMs = 1200)
    {
        EnsureStarted();
        var w = _window;
        if (w != null && w.Handle != IntPtr.Zero)
        {
            SendMessageTimeout(w.Handle, WM_APP_RELOAD, IntPtr.Zero, IntPtr.Zero,
                SMTO_ABORTIFHUNG, (uint)Math.Max(100, timeoutMs), out _);
        }
        return _status;
    }

    public void TriggerRegion()
    {
        EnsureStarted();
        var w = _window;
        if (w != null) PostMessage(w.Handle, WM_APP_REGION, IntPtr.Zero, IntPtr.Zero);
    }

    public void TriggerFullscreen()
    {
        EnsureStarted();
        var w = _window;
        if (w != null) PostMessage(w.Handle, WM_APP_FULL, IntPtr.Zero, IntPtr.Zero);
    }

    private void OnAppMessage(int msg)
    {
        switch (msg)
        {
            case WM_APP_RELOAD:
                ApplyHotkeys();
                break;
            case WM_APP_REGION:
                StartRegionCapture();
                break;
            case WM_APP_FULL:
                StartFullscreenCapture();
                break;
        }
    }

    private void OnHotkey(int id)
    {
        if (id == RegionHotkeyId) StartRegionCapture();
        else if (id == FullHotkeyId) StartFullscreenCapture();
    }

    private void ApplyHotkeys()
    {
        var w = _window;
        if (w == null || w.Handle == IntPtr.Zero) return;

        if (_regionRegistered) UnregisterHotKey(w.Handle, RegionHotkeyId);
        if (_fullRegistered) UnregisterHotKey(w.Handle, FullHotkeyId);
        _regionRegistered = false;
        _fullRegistered = false;

        var cfg = CapturasConfig.Load(_settings);
        bool regionOk = false, fullOk = false;
        if (cfg.Enabled)
        {
            if (cfg.RegionVk > 0)
            {
                regionOk = RegisterHotKey(w.Handle, RegionHotkeyId,
                    (uint)(cfg.RegionMods | (int)MOD_NOREPEAT), (uint)cfg.RegionVk);
                _regionRegistered = regionOk;
                if (!regionOk)
                    _log.LogWarning($"Capturas: no se pudo registrar el atajo de región (VK {cfg.RegionVk}).");
            }
            if (cfg.FullVk > 0)
            {
                fullOk = RegisterHotKey(w.Handle, FullHotkeyId,
                    (uint)(cfg.FullMods | (int)MOD_NOREPEAT), (uint)cfg.FullVk);
                _fullRegistered = fullOk;
                if (!fullOk)
                    _log.LogWarning($"Capturas: no se pudo registrar el atajo de pantalla completa (VK {cfg.FullVk}).");
            }
        }

        var status = new HotkeyStatus
        {
            Enabled = cfg.Enabled, RegionOk = regionOk, FullOk = fullOk,
            RegionVk = cfg.RegionVk, RegionMods = cfg.RegionMods,
            FullVk = cfg.FullVk, FullMods = cfg.FullMods
        };
        _status = status;
        try { StatusChanged?.Invoke(status); }
        catch { }
    }

    private CapturasConfig CurrentEnabledConfig()
    {
        var cfg = CapturasConfig.Load(_settings);
        return cfg.Enabled ? cfg : null!;
    }

    // ===== Captura por región =====

    private void StartRegionCapture()
    {
        var cfg = CurrentEnabledConfig();
        if (cfg == null || _busy) return;
        _busy = true;
        Bitmap? frozen = null;
        try
        {
            Rectangle virtualScreen = SystemInformation.VirtualScreen;
            frozen = CaptureEngine.CaptureRect(virtualScreen, cfg.IncludeCursor);

            Rectangle cropRect;
            using (var overlay = new RegionOverlayForm(frozen))
            {
                if (overlay.ShowDialog() != DialogResult.OK)
                {
                    frozen.Dispose();
                    return;
                }
                cropRect = overlay.SelectedBitmapRect;
            }
            cropRect.Intersect(new Rectangle(0, 0, frozen.Width, frozen.Height));
            if (cropRect.Width < 1 || cropRect.Height < 1)
            {
                frozen.Dispose();
                return;
            }

            Bitmap cropped = frozen.Clone(cropRect, PixelFormat.Format32bppArgb);
            frozen.Dispose();
            frozen = null;

            bool copied = false;
            if (cfg.AutoCopy) copied = CaptureEngine.TryCopyToClipboard(cropped);

            try
            {
                using var editor = new EditorForm(cropped, cfg, _settings, _log, copied);
                editor.ShowDialog();
            }
            catch
            {
                cropped.Dispose();
                throw;
            }
        }
        catch (Exception ex)
        {
            frozen?.Dispose();
            _log.LogWarning($"Capturas: falló la captura por región: {ex.Message}");
            ShowToast(null, Bridge.T("No se pudo capturar"), ex.Message, null, null);
        }
        finally
        {
            _busy = false;
        }
    }

    // ===== Captura de pantalla completa instantánea =====

    private void StartFullscreenCapture()
    {
        var cfg = CurrentEnabledConfig();
        if (cfg == null || _busy) return;
        _busy = true;
        try
        {
            Rectangle bounds = cfg.FullscreenMode == "monitor"
                ? Screen.FromPoint(Cursor.Position).Bounds
                : SystemInformation.VirtualScreen;
            using var bmp = CaptureEngine.CaptureRect(bounds, cfg.IncludeCursor);

            bool attemptedCopy = cfg.AutoCopy;
            bool copied = attemptedCopy && CaptureEngine.TryCopyToClipboard(bmp);

            string? savedPath = null;
            string? saveError = null;
            if (cfg.InstantAutoSave)
            {
                try { savedPath = CaptureEngine.SaveNewFile(bmp, cfg); }
                catch (Exception ex)
                {
                    saveError = ex.Message;
                    _log.LogWarning($"Capturas: no se pudo guardar la captura instantánea: {ex.Message}");
                }
            }

            if (!cfg.ShowToast) return;

            Bitmap? thumb = null;
            try { thumb = CaptureEngine.CreateThumbnail(bmp); }
            catch { }

            string title, detail;
            if (savedPath != null)
            {
                title = copied ? Bridge.T("Captura copiada y guardada") : Bridge.T("Captura guardada");
                detail = Bridge.T("Guardada en {0}", Path.GetFileName(savedPath));
            }
            else if (copied)
            {
                title = Bridge.T("Captura copiada");
                detail = saveError != null
                    ? Bridge.T("No se pudo guardar: {0}", saveError)
                    : Bridge.T("Copiada al portapapeles");
            }
            else if (saveError != null)
            {
                title = Bridge.T("No se pudo guardar");
                detail = Bridge.T("No se pudo guardar: {0}", saveError);
            }
            else if (attemptedCopy)
            {
                title = Bridge.T("No se pudo copiar");
                detail = Bridge.T("El portapapeles está ocupado. Intentá de nuevo.");
            }
            else
            {
                title = Bridge.T("Captura realizada");
                detail = Bridge.T("No se copió ni guardó: revisá los ajustes.");
            }
            string? hint = savedPath != null ? Bridge.T("Clic para abrir la captura") : null;
            ShowToast(thumb, title, detail, savedPath, hint);
        }
        catch (Exception ex)
        {
            _log.LogWarning($"Capturas: falló la captura de pantalla completa: {ex.Message}");
            ShowToast(null, Bridge.T("No se pudo capturar"), ex.Message, null, null);
        }
        finally
        {
            _busy = false;
        }
    }

    private void ShowToast(Bitmap? thumbnail, string title, string detail, string? openPath, string? openHint)
    {
        try
        {
            var toast = new ToastForm(thumbnail, title, detail, openPath, openHint);
            toast.Show();
        }
        catch (Exception ex)
        {
            thumbnail?.Dispose();
            _log.LogWarning($"Capturas: no se pudo mostrar el aviso: {ex.Message}");
        }
    }

    private void SafeLog(string message)
    {
        try { _log.LogWarning(message); } catch { }
    }
}
