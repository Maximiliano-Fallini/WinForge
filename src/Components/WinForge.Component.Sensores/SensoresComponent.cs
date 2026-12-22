using System;
using WHPO.Core.Components;

namespace WinForge.Component.Sensores;

/// <summary>Componente "Monitor de sensores": temperaturas, voltajes y frecuencias en vivo.</summary>
public sealed class SensoresComponent : IWinForgeComponent
{
    public string Id => "sensores";
    public string Name => "Monitor de sensores";
    public string Description => "Sensores del equipo en vivo: temperaturas, voltajes y frecuencias.";
    public string IconGlyph => "\uE957";
    public ComponentCategory Category => ComponentCategory.Monitoreo;
    public string Version => "1.0.0";
    public string MinAppVersion => "";
    public bool IsCore => false;

    public object CreatePage(IServiceProvider services) => new SensoresPage(services);
}
