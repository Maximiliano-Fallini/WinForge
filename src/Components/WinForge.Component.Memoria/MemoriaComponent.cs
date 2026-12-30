using System;
using WHPO.Core.Components;
using WHPO.Core.Services.Interfaces;

namespace WinForge.Component.Memoria;

/// <summary>Componente "Memoria": limpieza inteligente y automática de la caché en la memoria RAM.</summary>
public sealed class MemoriaComponent : IWinForgeComponent, IWinForgeActiveState
{
    public string Id => "memoria";
    public string Name => "Memoria";
    public string Description => "Limpieza inteligente y automática de la caché en la memoria RAM.";
    public string IconGlyph => "\uEEA0";
    public ComponentCategory Category => ComponentCategory.Rendimiento;
    public string Version => "1.0.4";
    public string MinAppVersion => "";
    public bool IsCore => false;

    public object CreatePage(IServiceProvider services) => new MemoriaPage(services);

    public bool IsActive(IServiceProvider services)
    {
        var memory = services.GetService(typeof(IMemoryService)) as IMemoryService;
        return memory?.IsAutoCleanupActive ?? false;
    }
}
