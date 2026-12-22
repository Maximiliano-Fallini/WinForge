using System;
using WHPO.Core.Components;

namespace WinForge.Component.Overlay;

/// <summary>Componente "Overlay de métricas": superposición de FPS, CPU, GPU y RAM sobre los juegos.</summary>
public sealed class OverlayComponent : IWinForgeComponent
{
    public string Id => "overlay";
    public string Name => "Overlay de métricas";
    public string Description => "Métricas en superposición: FPS, CPU, GPU, RAM, 1% low, etc.";
    public string IconGlyph => "\uE95A";
    public ComponentCategory Category => ComponentCategory.Monitoreo;
    public string Version => "1.0.0";
    public string MinAppVersion => "";
    public bool IsCore => false;

    public object CreatePage(IServiceProvider services) => new OverlayPage();
}
