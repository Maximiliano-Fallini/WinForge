using System;
using WHPO.Core.Components;
using WHPO.Core.Services.Interfaces;

namespace WinForge.Component.Overlay;

/// <summary>Componente "Overlay de métricas": superposición de FPS, CPU, GPU y RAM sobre los juegos.</summary>
public sealed class OverlayComponent : IWinForgeComponent, IWinForgeBackgroundComponent, IWinForgeActiveState
{
    public string Id => "overlay";
    public string Name => "Overlay de métricas";
    public string Description => "Métricas en superposición: FPS, CPU, GPU, RAM, 1% low, etc.";
    public string IconGlyph => "\uE95A";
    public ComponentCategory Category => ComponentCategory.Monitoreo;
    public string Version => "1.0.2";
    public string MinAppVersion => "";
    public bool IsCore => false;

    public object CreatePage(IServiceProvider services) => new OverlayPage();

    public bool IsActive(IServiceProvider services)
    {
        var settings = services.GetService(typeof(ISettingsService)) as ISettingsService;
        return settings?.Get("overlay.enabled", false) ?? false;
    }

    /// <summary>
    /// Deja vivo el atajo de activar/desactivar desde el arranque, aunque el overlay
    /// esté apagado (la app lo apaga al iniciar). El overlay en sí solo arranca cuando
    /// el usuario lo enciende con el switch o con el atajo.
    /// </summary>
    public void StartBackground(IServiceProvider services)
    {
        var settings = services.GetService(typeof(ISettingsService)) as ISettingsService;
        if (settings == null) return;
        OverlayToggle.GetOrCreate(services).EnsureStarted();
    }
}
