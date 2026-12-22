using System;
using WHPO.Core.Components;

namespace WinForge.Component.Autoclicker;

/// <summary>Componente "Autoclicker": clics automáticos configurables con hotkey global.</summary>
public sealed class AutoclickerComponent : IWinForgeComponent
{
    public string Id => "autoclicker";
    public string Name => "Autoclicker";
    public string Description => "Clics automáticos configurables con hotkey global.";
    public string IconGlyph => "\uE962";
    public ComponentCategory Category => ComponentCategory.Juego;
    public string Version => "1.0.0";
    public string MinAppVersion => "";
    public bool IsCore => false;

    public object CreatePage(IServiceProvider services) => new AutoclickerPage(services);
}
