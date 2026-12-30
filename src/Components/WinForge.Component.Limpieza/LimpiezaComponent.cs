using System;
using WHPO.Core.Components;

namespace WinForge.Component.Limpieza;

/// <summary>Componente "Limpieza del dispositivo": limpieza de disco, buscador de duplicados y apps de inicio.</summary>
public sealed class LimpiezaComponent : IWinForgeComponent
{
    public string Id => "limpieza";
    public string Name => "Limpieza del dispositivo";
    public string Description => "Liberá espacio en el disco: caché, temporales, papelera, duplicados y apps de inicio.";
    public string IconGlyph => "\uEA99";
    public ComponentCategory Category => ComponentCategory.Sistema;
    public string Version => "1.0.0";
    public string MinAppVersion => "";
    public bool IsCore => false;

    public object CreatePage(IServiceProvider services) => new LimpiezaPage(services);
}
