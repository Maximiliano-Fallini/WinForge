using System;
using WHPO.Core.Components;
using WHPO.Core.Services.Interfaces;

namespace WinForge.Component.Ventiladores;

/// <summary>Componente "Ventiladores": curvas PWM por sensor vía driver PawnIO.</summary>
public sealed class VentiladoresComponent : IWinForgeComponent, IWinForgeBackgroundComponent, IWinForgeActiveState
{
    public string Id => "ventiladores";
    public string Name => "Ventiladores";
    public string Description => "Curvas PWM por sensor (CPU/GPU/placa) vía driver PawnIO, con autostart al iniciar sesión.";
    public string IconGlyph => "\uE72E";
    public ComponentCategory Category => ComponentCategory.Monitoreo;
    public string Version => "1.0.3";
    public string MinAppVersion => "";
    public bool IsCore => false;

    public object CreatePage(IServiceProvider services) => new VentiladoresPage();

    public bool IsActive(IServiceProvider services)
    {
        var settings = services.GetService(typeof(ISettingsService)) as ISettingsService;
        return settings?.Get("fancontrol.enabled", true) ?? false;
    }

    /// <summary>
    /// Deja vivo el atajo de activar/desactivar desde el arranque, aunque el
    /// control de ventiladores esté desactivado.
    /// </summary>
    public void StartBackground(IServiceProvider services)
    {
        var settings = services.GetService(typeof(ISettingsService)) as ISettingsService;
        if (settings == null) return;
        VentiladoresToggle.GetOrCreate(services).EnsureStarted();
    }
}
