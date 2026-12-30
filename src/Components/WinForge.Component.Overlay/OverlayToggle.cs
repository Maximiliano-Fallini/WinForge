using System;
using WHPO.Core.Components;
using WHPO.Core.Services.Interfaces;

namespace WinForge.Component.Overlay;

/// <summary>
/// Estado compartido del atajo global que activa o desactiva el overlay.
/// Lo usan el arranque en segundo plano (OverlayComponent) y la página.
/// </summary>
internal static class OverlayToggle
{
    private static readonly object Sync = new();
    private static ToggleHotkey? _toggle;
    private static IServiceProvider? _services;

    public static ToggleHotkey GetOrCreate(IServiceProvider services)
    {
        lock (Sync)
        {
            if (_toggle != null) return _toggle;
            _services = services;
            var settings = services.GetService(typeof(ISettingsService)) as ISettingsService
                ?? throw new InvalidOperationException("Overlay: falta ISettingsService.");
            var log = services.GetService(typeof(ILoggingService)) as ILoggingService;
            _toggle = new ToggleHotkey(settings, log, "Overlay", "overlay.enabled", false,
                "overlay.toggleHotkeyVk", "overlay.toggleHotkeyMods", OnHotkeyToggle);
            return _toggle;
        }
    }

    private static void OnHotkeyToggle(bool enabled)
    {
        var services = _services;
        if (services == null) return;
        var settings = services.GetService(typeof(ISettingsService)) as ISettingsService;
        var log = services.GetService(typeof(ILoggingService)) as ILoggingService;
        if (settings == null || log == null) return;

        var dispatcher = services.GetService(typeof(IUiDispatcher)) as IUiDispatcher;
        if (dispatcher == null)
        {
            log.LogWarning("Overlay: no hay despachador de UI para el atajo de activación.");
            return;
        }

        void Apply()
        {
            try
            {
                // La ventana es WinForms y el servicio captura el DispatcherQueue del
                // hilo de UI: se crea y se cambia el estado siempre en ese hilo.
                var overlay = OverlayServiceHost.Get(settings, log);
                overlay.Enabled = enabled;
                log.LogInfo($"Overlay: {(enabled ? "activado" : "desactivado")} por atajo global.");
            }
            catch (Exception ex)
            {
                log.LogWarning($"Overlay: atajo de activación: {ex.Message}");
            }
        }

        if (dispatcher.HasThreadAccess) Apply();
        else if (!dispatcher.TryEnqueue(Apply))
            log.LogWarning("Overlay: no se pudo enviar el atajo de activación al hilo de UI.");
    }
}
