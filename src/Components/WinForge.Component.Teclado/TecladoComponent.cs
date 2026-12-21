using System;
using WHPO.Core.Components;

namespace WinForge.Component.Teclado;

/// <summary>Componente "Filtro de teclas": repetición del teclado en milisegundos y filtro de
/// pulsaciones (FilterKeys), aplicado en vivo y con opción de guardarlo en el registro.</summary>
public sealed class TecladoComponent : IWinForgeComponent
{
    public string Id => "teclado";
    public string Name => "Filtro de teclas";
    public string Description => "Repetición del teclado en milisegundos y filtro de pulsaciones (FilterKeys).";
    public string IconGlyph => "\uE765";
    public ComponentCategory Category => ComponentCategory.Latencia;
    public string Version => "1.0.0";
    public string MinAppVersion => "";
    public bool IsCore => false;

    public object CreatePage(IServiceProvider services) => new TecladoPage(services);
}
