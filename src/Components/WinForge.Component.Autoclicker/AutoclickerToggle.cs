using System;
using System.Globalization;
using WHPO.Core.Components;
using WHPO.Core.Services.Interfaces;

namespace WinForge.Component.Autoclicker;

/// <summary>
/// Estado compartido del atajo global que activa o desactiva el autoclicker.
/// Lo usan el arranque en segundo plano (AutoclickerComponent) y la página.
/// </summary>
internal static class AutoclickerToggle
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
                ?? throw new InvalidOperationException("Autoclicker: falta ISettingsService.");
            var logging = services.GetService(typeof(ILoggingService)) as ILoggingService;
            _toggle = new ToggleHotkey(settings, logging, "Autoclicker", "autoclicker.enabled", true,
                "autoclicker.toggleHotkeyVk", "autoclicker.toggleHotkeyMods", OnHotkeyToggle);
            return _toggle;
        }
    }

    private static void OnHotkeyToggle(bool enabled)
    {
        var services = _services;
        if (services == null) return;
        var clicker = services.GetService(typeof(IAutoClickerService)) as IAutoClickerService;
        var logging = services.GetService(typeof(ILoggingService)) as ILoggingService;
        if (clicker == null) return;

        if (!enabled)
        {
            try { clicker.Stop(); clicker.UnregisterHotKey(); } catch { }
            logging?.LogInfo("Autoclicker: desactivado por atajo global.");
            return;
        }

        RegisterStartStopHotkey(services, onlyIfHotkeyActive: false);
        logging?.LogInfo("Autoclicker: activado por atajo global.");
    }

    /// <summary>
    /// Configura el servicio con los ajustes guardados y registra la hotkey de
    /// iniciar/detener. Al iniciar la app solo se registra si el usuario ya la usó
    /// (hotkeyActive); al encenderlo con el atajo de activación se registra siempre.
    /// </summary>
    public static void RegisterStartStopHotkey(IServiceProvider services, bool onlyIfHotkeyActive)
    {
        var clicker = services.GetService(typeof(IAutoClickerService)) as IAutoClickerService;
        var settings = services.GetService(typeof(ISettingsService)) as ISettingsService;
        var logging = services.GetService(typeof(ILoggingService)) as ILoggingService;
        if (clicker == null || settings == null) return;
        if (onlyIfHotkeyActive && !settings.Get("autoclicker.hotkeyActive", false)) return;

        try
        {
            double intervalMs = settings.Get("autoclicker.intervalMs", 100.0);
            if (!double.IsFinite(intervalMs) || intervalMs < 1.0) intervalMs = 100.0;
            bool limitOn = settings.Get("autoclicker.limitEnabled", false);
            int? maxClicks = limitOn ? Math.Max(1, settings.Get("autoclicker.maxClicks", 100)) : (int?)null;
            bool durationOn = settings.Get("autoclicker.durationEnabled", false);
            double durationMs = settings.Get("autoclicker.maxDurationMs", 0.0);
            if (!double.IsFinite(durationMs) || durationMs < 0.0) durationMs = 0.0;
            TimeSpan? maxDuration = durationOn && durationMs >= 1.0 ? TimeSpan.FromMilliseconds(durationMs) : (TimeSpan?)null;
            bool doubleClick = settings.Get("autoclicker.doubleClick", false);
            bool cornerStop = settings.Get("autoclicker.cornerStop", false);
            int? posX = ParseOptionalInt(settings.Get("autoclicker.posX", ""));
            int? posY = ParseOptionalInt(settings.Get("autoclicker.posY", ""));
            clicker.Configure(TimeSpan.FromMilliseconds(intervalMs), maxClicks, maxDuration, TimeSpan.FromSeconds(3),
                doubleClick, cornerStop, posX, posY);

            var key = (uint)settings.Get("autoclicker.hotkeyVk", 0x75); // F6
            if (key == 0) return;
            bool alt = settings.Get("autoclicker.hotkeyAlt", false);
            bool ctrl = settings.Get("autoclicker.hotkeyCtrl", false);
            bool shift = settings.Get("autoclicker.hotkeyShift", false);
            bool win = settings.Get("autoclicker.hotkeyWin", false);
            if (!clicker.RegisterHotKey(key, alt, ctrl, shift, win))
            {
                logging?.LogWarning($"Autoclicker: no se pudo registrar la hotkey global al iniciar (tecla {key}).");
            }
            else if (!settings.Get("autoclicker.hotkeyActive", false))
            {
                settings.Set("autoclicker.hotkeyActive", true);
                settings.Save();
            }
        }
        catch (Exception ex)
        {
            logging?.LogWarning($"Autoclicker: no se pudo iniciar la hotkey global: {ex.Message}");
        }
    }

    private static int? ParseOptionalInt(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        return int.TryParse(text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : null;
    }
}
