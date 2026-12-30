using System;
using WHPO.Core.Components;
using WHPO.Core.Services.Interfaces;

namespace WinForge.Component.Autoclicker;

/// <summary>Componente "Autoclicker": clics automáticos configurables con hotkey global.</summary>
public sealed class AutoclickerComponent : IWinForgeComponent, IWinForgeBackgroundComponent, IWinForgeActiveState
{
    public string Id => "autoclicker";
    public string Name => "Autoclicker";
    public string Description => "Clics automáticos configurables con hotkey global.";
    public string IconGlyph => "\uE962";
    public ComponentCategory Category => ComponentCategory.Juego;
    public string Version => "1.0.2";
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
        // El atajo de activar/desactivar se vigila siempre, aunque el autoclicker
        // esté apagado o la hotkey de iniciar/detener todavía no se haya usado.
        AutoclickerToggle.GetOrCreate(services).EnsureStarted();

        var settings = services.GetService(typeof(ISettingsService)) as ISettingsService;
        if (settings == null) return;
        if (!settings.Get("autoclicker.enabled", true)) return;
        AutoclickerToggle.RegisterStartStopHotkey(services, onlyIfHotkeyActive: true);
    }

    public bool IsActive(IServiceProvider services)
    {
        var settings = services.GetService(typeof(ISettingsService)) as ISettingsService;
        return settings?.Get("autoclicker.enabled", true) ?? false;
    }

}
