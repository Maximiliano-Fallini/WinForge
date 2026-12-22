using System;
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

    private CancellationTokenSource? _playCts;
    private string? _playingName;
    private bool _started;

    public MacroHotkeys(IMacroService macroService, ISettingsService settingsService, ILoggingService loggingService)
    {
        _macroService = macroService;
        _settingsService = settingsService;
        _loggingService = loggingService;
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

    private void OnHotkeyTriggered(MacroDefinition macro)
    {
        if (!Enabled) return;
        lock (_lock)
        {
            if (_playCts != null && _playingName == macro.Name)
            {
                _playCts.Cancel();
                return;
            }
            if (_playCts != null) _playCts.Cancel();

            var cts = new CancellationTokenSource();
            _playCts = cts;
            _playingName = macro.Name;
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
