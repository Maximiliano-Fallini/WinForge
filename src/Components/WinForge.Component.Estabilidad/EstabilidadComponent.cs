using System;
using WHPO.Core.Components;

namespace WinForge.Component.Estabilidad;

/// <summary>Componente "Test de estabilidad": pruebas de estrés para validar la estabilidad del equipo.</summary>
public sealed class EstabilidadComponent : IWinForgeComponent
{
    public string Id => "estabilidad";
    public string Name => "Test de estabilidad";
    public string Description => "Pruebas de estrés para validar la estabilidad del equipo.";
    public string IconGlyph => "\uE9D2";
    public ComponentCategory Category => ComponentCategory.Monitoreo;
    public string Version => "1.0.0";
    public string MinAppVersion => "";
    public bool IsCore => false;

    public object CreatePage(IServiceProvider services) => new EstabilidadPage(services);
}
