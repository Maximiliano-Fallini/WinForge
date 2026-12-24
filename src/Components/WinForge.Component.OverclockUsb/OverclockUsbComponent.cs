using System;
using WHPO.Core.Components;

namespace WinForge.Component.OverclockUsb;

/// <summary>Componente "Overclock USB": aumenta la frecuencia de sondeo de dispositivos USB.</summary>
public sealed class OverclockUsbComponent : IWinForgeComponent
{
    public string Id => "overclockusb";
    public string Name => "Overclock USB";
    public string Description => "Aumenta la frecuencia de sondeo (polling rate) de los dispositivos USB para reducir la latencia de entrada (input lag).";
    public string IconGlyph => "\uE88E";
    public ComponentCategory Category => ComponentCategory.Latencia;
    public string Version => "1.0.4";
    public string MinAppVersion => "";
    public bool IsCore => false;

    public object CreatePage(IServiceProvider services) => new OverclockUsbPage();
}
