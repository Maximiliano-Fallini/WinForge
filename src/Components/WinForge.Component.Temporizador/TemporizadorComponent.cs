using System;
using WHPO.Core.Components;
using WHPO.Core.Services.Interfaces;

namespace WinForge.Component.Temporizador;

/// <summary>Componente "Resolución del Temporizador": petición de resolución del temporizador de
/// Windows (GlobalTimerResolutionRequest / NtSetTimerResolution) para reducir el input lag.</summary>
public sealed class TemporizadorComponent : IWinForgeComponent, IWinForgeActiveState
{
    public string Id => "temporizador";
    public string Name => "Resolución del Temporizador";
    public string Description => "Ajuste de latencia: habilita la regla de Windows GlobalTimerResolutionRequest para reducir la latencia de entrada (input lag).";
    public string IconGlyph => "\uE823";
    public ComponentCategory Category => ComponentCategory.Latencia;
    public string Version => "1.0.3";
    public string MinAppVersion => "";
    public bool IsCore => false;

    public object CreatePage(IServiceProvider services) => new TemporizadorPage(services);

    public bool IsActive(IServiceProvider services)
    {
        var settings = services.GetService(typeof(ISettingsService)) as ISettingsService;
        return settings?.Get("timer.autoStart", false) ?? false;
    }
}
