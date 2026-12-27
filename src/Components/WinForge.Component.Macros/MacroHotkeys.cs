using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using WHPO.Core.Services.Interfaces;

namespace WinForge.Component.Macros;

/// <summary>
/// Orquesta la reproducción de macros por atajo global dentro del componente
/// (mismo comportamiento que el servicio de la app: vigilante lazy, toggle al
/// repetir el atajo y estado activado/desactivado persistido en settings).
/// </summary>
internal sealed class MacroHotkeys
{
    private readonly IMacroService _macroService;
    private readonly ISettingsService _settingsService;
    private readonly ILoggingService _loggingService;
    private readonly object _lock = new();

    // Instancia única por proceso del componente: la comparten el arranque de la app
    // (MacrosComponent.StartBackground) y la página, así no quedan dos vigilantes de
    // atajos ni dos hilos de activación/desactivación.
    private static readonly object InstanceLock = new();
    private static MacroHotkeys? _instance;

    private CancellationTokenSource? _playCts;
    private string? _playingName;
    private bool _started;

    // Atajo global para activar/desactivar las macros (independiente de los atajos de
    // cada macro y activo también con las macros desactivadas).
    public const string ToggleHotkeyVkKey = "macros.toggleHotkeyVk";
    public const string ToggleHotkeyModsKey = "macros.toggleHotkeyMods";
    private const int ModAlt = 0x1;
    private const int ModCtrl = 0x2;
    private const int ModShift = 0x4;
    private const int ModWin = 0x8;
    private Thread? _toggleThread;
    private volatile bool _toggleStop;
    private volatile bool _toggleArmPending;
    private int _toggleVk;
    private int _toggleMods;

    /// <summary>El atajo de activar/desactivar cambió el estado (se dispara en hilo de fondo).</summary>
    public event Action? EnabledChanged;

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);
    private static bool IsDown(int vk) => (GetAsyncKeyState(vk) & 0x8000) != 0;

    public MacroHotkeys(IMacroService macroService, ISettingsService settingsService, ILoggingService loggingService)
    {
        _macroService = macroService;
        _settingsService = settingsService;
        _loggingService = loggingService;
    }

    /// <summary>Devuelve la instancia única del componente, creándola si hace falta.</summary>
    public static MacroHotkeys GetOrCreate(IMacroService macroService, ISettingsService settingsService, ILoggingService loggingService)
    {
        lock (InstanceLock)
        {
            return _instance ??= new MacroHotkeys(macroService, settingsService, loggingService);
        }
    }

    public bool Enabled
    {
        get
        {
            try { return _settingsService.Get("macrosEnabled", true); }
            catch { return true; }
        }
        set
        {
            try
            {
                _settingsService.Set("macrosEnabled", value);
                _settingsService.Save();
                if (!value) Stop();
            }
            catch (Exception ex)
            {
                _loggingService.LogWarning($"Macros: no se pudo guardar el estado: {ex.Message}");
            }
        }
    }

    public void EnsureStarted()
    {
        // El atajo de activar/desactivar se vigila siempre, aunque las macros estén
        // apagadas: es justo cuando hace falta para volver a encenderlas.
        EnsureToggleWatcher();
        System.Collections.Generic.List<MacroDefinition> armed;
        try { armed = _macroService.Load(); }
        catch { return; }
        try { _macroService.UpdateArmedMacros(armed); }
        catch (Exception ex)
        {
            _loggingService.LogWarning($"Macros: no se pudieron actualizar las macros armadas: {ex.Message}");
            return;
        }
        if (!Enabled) return;
        if (!armed.Any(m => m.HotkeyVk != 0 && m.Steps.Count > 0)) return;
        lock (_lock)
        {
            if (_started) return;
            _started = true;
        }
        try
        {
            _macroService.StartHotkeyWatcher(OnHotkeyTriggered, () => Enabled);
        }
        catch (Exception ex)
        {
            lock (_lock) { _started = false; }
            _loggingService.LogWarning($"Macros: no se pudo iniciar el vigilante: {ex.Message}");
        }
    }

    public void StopIfPlaying(string macroName)
    {
        lock (_lock)
        {
            if (_playingName == null || _playingName != macroName) return;
            _playCts?.Cancel();
        }
    }

    public void Stop()
    {
        lock (_lock) { _playCts?.Cancel(); }
        try { _macroService.StopHotkeyWatcher(); } catch { }
        lock (_lock) { _started = false; }
    }

    /// <summary>
    /// Guarda el atajo global que activa o desactiva las macros. Queda pendiente de
    /// "armar" hasta que se suelten las teclas: si no, la misma pulsación que lo asigna
    /// lo dispararía en el acto.
    /// </summary>
    public void SetToggleHotkey(int vk, int mods)
    {
        _toggleArmPending = true;
        _toggleVk = vk;
        _toggleMods = mods;
        try
        {
            _settingsService.Set(ToggleHotkeyVkKey, vk);
            _settingsService.Set(ToggleHotkeyModsKey, mods);
            _settingsService.Save();
        }
        catch (Exception ex)
        {
            _loggingService.LogWarning($"Macros: no se pudo guardar el atajo de activación: {ex.Message}");
        }
    }

    /// <summary>
    /// Vigilante del atajo de activar/desactivar: hilo propio, aparte del vigilante de
    /// macros de MacroService, porque tiene que seguir vivo con las macros desactivadas.
    /// </summary>
    private void EnsureToggleWatcher()
    {
        if (_toggleThread != null && _toggleThread.IsAlive) return;
        lock (_lock)
        {
            if (_toggleThread != null && _toggleThread.IsAlive) return;
            try
            {
                _toggleVk = _settingsService.Get(ToggleHotkeyVkKey, 0);
                _toggleMods = _settingsService.Get(ToggleHotkeyModsKey, 0);
            }
            catch { }
            _toggleArmPending = true;
            _toggleStop = false;
            _toggleThread = new Thread(ToggleLoop) { IsBackground = true, Name = "MacrosToggleHotkey" };
            _toggleThread.Start();
        }
    }

    private void ToggleLoop()
    {
        bool was = false;
        while (!_toggleStop)
        {
            int vk = _toggleVk, mods = _toggleMods;
            if (vk == 0)
            {
                was = false;
                _toggleArmPending = false;
                Thread.Sleep(150);
                continue;
            }
            bool down = HotkeyDown(vk, mods);
            if (_toggleArmPending)
            {
                // Asignado recién o recién arrancado: esperar a que se suelten las teclas
                // para no disparar con la misma pulsación que lo configuró.
                was = down;
                if (!down) _toggleArmPending = false;
                Thread.Sleep(50);
                continue;
            }
            if (down && !was)
            {
                try
                {
                    bool next = !Enabled;
                    Enabled = next;
                    if (next) EnsureStarted();
                    EnabledChanged?.Invoke();
                }
                catch (Exception ex)
                {
                    _loggingService.LogWarning($"Macros: atajo de activación: {ex.Message}");
                }
            }
            was = down;
            Thread.Sleep(50);
        }
    }

    /// <summary>
    /// La combinación se considera presionada cuando la tecla está abajo Y los
    /// modificadores coinciden exactamente (mismo criterio que MacroService).
    /// </summary>
    private static bool HotkeyDown(int vk, int mods)
    {
        if (!IsDown(vk)) return false;
        bool ok = true;
        ok &= (mods & ModCtrl) != 0 ? IsDown(0x11) : !IsDown(0x11);
        ok &= (mods & ModShift) != 0 ? IsDown(0x10) : !IsDown(0x10);
        ok &= (mods & ModAlt) != 0 ? IsDown(0x12) : !IsDown(0x12);
        ok &= (mods & ModWin) != 0 ? (IsDown(0x5B) || IsDown(0x5C)) : (!IsDown(0x5B) && !IsDown(0x5C));
        return ok;
    }

    private void OnHotkeyTriggered(MacroDefinition macro)
    {
        if (!Enabled) return;
        lock (_lock)
        {
            if (_playCts != null && _playingName == macro.Name)
            {
                _playCts.Cancel();
                _loggingService.LogInfo($"Macros: reproducción de «{macro.Name}» cancelada por el atajo.");
                return;
            }
            if (_playCts != null) _playCts.Cancel();

            var cts = new CancellationTokenSource();
            _playCts = cts;
            _playingName = macro.Name;
            _loggingService.LogInfo($"Macros: reproduciendo «{macro.Name}» ({macro.Steps.Count} pasos) por atajo.");
            _ = PlayAsyncLoop(macro, cts);
        }
    }

    private async Task PlayAsyncLoop(MacroDefinition macro, CancellationTokenSource cts)
    {
        try
        {
            await _macroService.PlayAsync(macro, cts.Token);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _loggingService.LogWarning($"Macros: error reproduciendo macro: {ex.Message}");
        }
        lock (_lock)
        {
            if (!ReferenceEquals(_playCts, cts)) return;
            _playCts = null;
            _playingName = null;
        }
    }
}
