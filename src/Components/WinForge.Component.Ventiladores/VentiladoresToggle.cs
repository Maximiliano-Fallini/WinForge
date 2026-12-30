using System;
using WHPO.Core.Components;
using WHPO.Core.Services.Interfaces;

namespace WinForge.Component.Ventiladores;

/// <summary>
/// Estado compartido del atajo global que activa o desactiva el control de
/// ventiladores. Lo usan el arranque en segundo plano y la página.
/// </summary>
internal static class VentiladoresToggle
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
                ?? throw new InvalidOperationException("Ventiladores: falta ISettingsService.");
            var log = services.GetService(typeof(ILoggingService)) as ILoggingService;
            _toggle = new ToggleHotkey(settings, log, "Ventiladores", "fancontrol.enabled", true,
                "fancontrol.toggleHotkeyVk", "fancontrol.toggleHotkeyMods", OnHotkeyToggle);
            return _toggle;
        }
    }

    private static void OnHotkeyToggle(bool enabled)
    {
        var services = _services;
        if (services == null) return;
        var fan = services.GetService(typeof(IFanControlService)) as IFanControlService;
        var log = services.GetService(typeof(ILoggingService)) as ILoggingService;
        if (fan == null) return;
        try
        {
            fan.SetEnabled(enabled);
            log?.LogInfo($"Ventiladores: {(enabled ? "activados" : "desactivados")} por atajo global.");
        }
        catch (Exception ex)
        {
            log?.LogWarning($"Ventiladores: atajo de activación: {ex.Message}");
        }
    }
}
