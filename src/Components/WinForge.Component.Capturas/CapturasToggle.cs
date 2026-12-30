using System;
using WHPO.Core.Components;
using WHPO.Core.Services.Interfaces;

namespace WinForge.Component.Capturas;

/// <summary>
/// Estado compartido del atajo global que activa o desactiva las capturas.
/// Lo usan el arranque en segundo plano (CapturasComponent) y la página.
/// </summary>
internal static class CapturasToggle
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
                ?? throw new InvalidOperationException("Capturas: falta ISettingsService.");
            var log = services.GetService(typeof(ILoggingService)) as ILoggingService;
            _toggle = new ToggleHotkey(settings, log, "Capturas", "capturas.enabled", true,
                "capturas.toggleHotkeyVk", "capturas.toggleHotkeyMods", OnHotkeyToggle);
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
        try
        {
            ScreenCaptureHost.GetOrCreate(settings, log).ReloadAndGetStatus();
            log.LogInfo($"Capturas: {(enabled ? "activadas" : "desactivadas")} por atajo global.");
        }
        catch (Exception ex)
        {
            log.LogWarning($"Capturas: atajo de activación: {ex.Message}");
        }
    }
}
