using System;
using WHPO.Core.Components;
using WHPO.Core.Services.Interfaces;

namespace WinForge.Component.Macros;

/// <summary>Componente "Macros": secuencias de teclas y clics reproducidas con un atajo global.</summary>
public sealed class MacrosComponent : IWinForgeComponent, IWinForgeBackgroundComponent, IWinForgeActiveState
{
    public string Id => "macros";
    public string Name => "Macros";
    public string Description => "Grabá secuencias de teclas y clics y reproducilas con un atajo global.";
    public string IconGlyph => "\uE70F";
    public ComponentCategory Category => ComponentCategory.Juego;
    public string Version => "1.0.7";
    public string MinAppVersion => "";
    public bool IsCore => false;

    public object CreatePage(IServiceProvider services) => new MacrosPage(services);

    public bool IsActive(IServiceProvider services)
    {
        var settings = services.GetService(typeof(ISettingsService)) as ISettingsService;
        return settings?.Get("macrosEnabled", true) ?? false;
    }

    /// <summary>
    /// Los atajos de las macros y el atajo para activarlas/desactivarlas tienen que
    /// funcionar desde que se abre la app, sin esperar a que se abra la página. La
    /// página usa la misma instancia de MacroHotkeys (GetOrCreate), así no se duplican
    /// los vigilantes.
    /// </summary>
    public void StartBackground(IServiceProvider services)
    {
        var macroService = services.GetService(typeof(IMacroService)) as IMacroService;
        var settingsService = services.GetService(typeof(ISettingsService)) as ISettingsService;
        var loggingService = services.GetService(typeof(ILoggingService)) as ILoggingService;
        if (macroService == null || settingsService == null || loggingService == null) return;
        MacroHotkeys.GetOrCreate(macroService, settingsService, loggingService).EnsureStarted();
    }
}
