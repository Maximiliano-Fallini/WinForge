using System;
using WHPO.Core.Components;

namespace WinForge.Component.Macros;

/// <summary>Componente "Macros": secuencias de teclas y clics reproducidas con un atajo global.</summary>
public sealed class MacrosComponent : IWinForgeComponent
{
    public string Id => "macros";
    public string Name => "Macros";
    public string Description => "Grabá secuencias de teclas y clics y reproducilas con un atajo global.";
    public string IconGlyph => "\uE70F";
    public ComponentCategory Category => ComponentCategory.Juego;
    public string Version => "1.0.2";
    public string MinAppVersion => "";
    public bool IsCore => false;

    public object CreatePage(IServiceProvider services) => new MacrosPage(services);
}
