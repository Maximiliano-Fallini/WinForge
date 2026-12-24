using System;
using WHPO.Core.Components;

namespace WinForge.Component.ProcesosVivos;

/// <summary>Componente "Gestión de procesos": gestor de procesos del sistema con métricas y prioridades.</summary>
public sealed class ProcesosVivosComponent : IWinForgeComponent
{
    public string Id => "procesosvivos";
    public string Name => "Gestión de procesos";
    public string Description => "Gestor de procesos del sistema: también muestra métricas como recursos, prioridades y estados.";
    public string IconGlyph => "\uE9F5";
    public ComponentCategory Category => ComponentCategory.Monitoreo;
    public string Version => "1.0.1";
    public string MinAppVersion => "";
    public bool IsCore => false;

    public object CreatePage(IServiceProvider services) => new ProcesosPage();
}
