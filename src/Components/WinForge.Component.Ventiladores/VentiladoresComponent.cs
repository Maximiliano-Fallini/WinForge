using System;
using WHPO.Core.Components;

namespace WinForge.Component.Ventiladores;

/// <summary>Componente "Ventiladores": curvas PWM por sensor vía driver PawnIO.</summary>
public sealed class VentiladoresComponent : IWinForgeComponent
{
    public string Id => "ventiladores";
    public string Name => "Ventiladores";
    public string Description => "Curvas PWM por sensor (CPU/GPU/placa) vía driver PawnIO, con autostart al iniciar sesión.";
    public string IconGlyph => "\uE72E";
    public ComponentCategory Category => ComponentCategory.Monitoreo;
    public string Version => "1.0.1";
    public string MinAppVersion => "";
    public bool IsCore => false;

    public object CreatePage(IServiceProvider services) => new VentiladoresPage();
}
