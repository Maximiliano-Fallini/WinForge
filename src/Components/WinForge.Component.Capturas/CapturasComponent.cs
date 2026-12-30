using System;
using WHPO.Core.Components;
using WHPO.Core.Services.Interfaces;

namespace WinForge.Component.Capturas;

/// <summary>Componente "Capturas de pantalla": capturas estilo Lightshot con atajos globales y editor.</summary>
public sealed class CapturasComponent : IWinForgeComponent, IWinForgeBackgroundComponent, IWinForgeActiveState
{
    public string Id => "capturas";
    public string Name => "Capturas de pantalla";
    public string Description => "Capturá la pantalla al estilo Lightshot: región, pantalla completa, anotaciones y atajos configurables.";
    public string IconGlyph => "\uE722";
    public ComponentCategory Category => ComponentCategory.Sistema;
    public string Version => "1.0.1";
    public string MinAppVersion => "";
    public bool IsCore => false;

    public object CreatePage(IServiceProvider services) => new CapturasPage(services);

    public bool IsActive(IServiceProvider services)
    {
        var settings = services.GetService(typeof(ISettingsService)) as ISettingsService;
        return settings?.Get("capturas.enabled", true) ?? false;
    }

    /// <summary>
    /// Deja los atajos globales registrados al abrir la app, aunque la página no se
    /// haya abierto. La página comparte la misma instancia del host.
    /// </summary>
    public void StartBackground(IServiceProvider services)
    {
        var settings = services.GetService(typeof(ISettingsService)) as ISettingsService;
        var logging = services.GetService(typeof(ILoggingService)) as ILoggingService;
        if (settings == null || logging == null) return;
        CapturasToggle.GetOrCreate(services).EnsureStarted();
        ScreenCaptureHost.GetOrCreate(settings, logging).EnsureStarted();
    }
}
