using System;
using System.Globalization;
using WHPO.Core.Components;
using WHPO.Core.Services.Interfaces;

namespace WinForge.Component.Autoclicker;

/// <summary>Componente "Autoclicker": clics automáticos configurables con hotkey global.</summary>
public sealed class AutoclickerComponent : IWinForgeComponent, IWinForgeBackgroundComponent
{
    public string Id => "autoclicker";
    public string Name => "Autoclicker";
    public string Description => "Clics automáticos configurables con hotkey global.";
    public string IconGlyph => "\uE962";
    public ComponentCategory Category => ComponentCategory.Juego;
    public string Version => "1.0.1";
    public string MinAppVersion => "";
    public bool IsCore => false;

    public object CreatePage(IServiceProvider services) => new AutoclickerPage(services);

    /// <summary>
    /// Deja la hotkey global registrada al abrir la app, con la última configuración
    /// guardada, aunque la página no se haya abierto. Solo si el usuario ya usó el
    /// autoclicker (hotkeyActive): un componente recién instalado no captura teclas.
    /// </summary>
    public void StartBackground(IServiceProvider services)
    {
        var clicker = services.GetService(typeof(IAutoClickerService)) as IAutoClickerService;
        var settings = services.GetService(typeof(ISettingsService)) as ISettingsService;
        var logging = services.GetService(typeof(ILoggingService)) as ILoggingService;
        if (clicker == null || settings == null) return;
        if (!settings.Get("autoclicker.hotkeyActive", false)) return;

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
                logging?.LogWarning($"Autoclicker: no se pudo registrar la hotkey global al iniciar (tecla {key}).");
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
