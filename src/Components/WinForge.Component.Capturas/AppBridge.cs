using System;
using System.Collections.Generic;
using System.Reflection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using WHPO.Core.Services.Interfaces;

namespace WinForge.Component.Capturas;

/// <summary>
/// Puente con la app que hospeda el componente: textos traducidos (I18n), pinceles
/// del tema (ThemeBrushes) y la ventana principal, por reflexión a las clases estáticas
/// de la app. Si no hay app, devuelve valores neutros.
/// </summary>
internal static class Bridge
{
    private const string AppTypeName = "WHPO_UI.App";
    private const string I18NTypeName = "WHPO_UI.I18n";
    private const string ThemeBrushesTypeName = "WHPO_UI.ThemeBrushes";

    private static readonly object Sync = new();
    private static readonly List<Action> LanguageHandlers = new();
    private static bool _resolved;
    private static IServiceProvider? _services;
    private static MethodInfo? _translate;
    private static MethodInfo? _translateFormat;
    private static MethodInfo? _themeBrush;
    private static MethodInfo? _themeFill;
    private static PropertyInfo? _mainWindowProperty;
    private static bool _languageHooked;

    public static void Resolve()
    {
        if (_resolved) return;
        lock (Sync)
        {
            if (_resolved) return;
            bool ok = false;
            try
            {
                var appAssembly = Application.Current?.GetType().Assembly;
                if (appAssembly != null)
                {
                    var appType = appAssembly.GetType(AppTypeName, throwOnError: false);
                    _services = appType?.GetProperty("Services", BindingFlags.Public | BindingFlags.Static)?.GetValue(null) as IServiceProvider;
                    _mainWindowProperty = appType?.GetProperty("MainWindowInstance", BindingFlags.Public | BindingFlags.Static);
                    var i18n = appAssembly.GetType(I18NTypeName, throwOnError: false);
                    _translate = i18n?.GetMethod("T", BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(string) }, null);
                    _translateFormat = i18n?.GetMethod("T", BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(string), typeof(object?[]) }, null);
                    var brushes = appAssembly.GetType(ThemeBrushesTypeName, throwOnError: false);
                    _themeBrush = brushes?.GetMethod("Get", BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(string) }, null);
                    _themeFill = brushes?.GetMethod("Fill", BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(string) }, null);
                    ok = i18n != null;
                }
            }
            catch { ok = false; }
            _resolved = ok;
        }
    }

    public static IServiceProvider? Services { get { Resolve(); return _services; } }

    public static T? GetService<T>() where T : class
    {
        Resolve();
        try { return _services?.GetService(typeof(T)) as T; }
        catch { return null; }
    }

    public static string T(string source)
    {
        Resolve();
        try { return _translate?.Invoke(null, new object[] { source }) as string ?? source; }
        catch { return source; }
    }

    public static string T(string template, params object?[] args)
    {
        Resolve();
        try
        {
            return _translateFormat?.Invoke(null, new object?[] { template, args }) as string
                   ?? string.Format(template, args);
        }
        catch { return template; }
    }

    /// <summary>Pincel del tema activo. Para superficies (cards) usa el relleno de la app.</summary>
    public static Brush Brush(string key)
    {
        Resolve();
        try { if (_themeFill?.Invoke(null, new object[] { key }) is Brush surface) return surface; } catch { }
        try { if (_themeBrush?.Invoke(null, new object[] { key }) is Brush brush) return brush; } catch { }
        try
        {
            if (Application.Current?.Resources?.TryGetValue(key, out var value) == true && value is Brush fallback)
                return fallback;
        }
        catch { }
        return new SolidColorBrush(Windows.UI.Color.FromArgb(128, 128, 128, 128));
    }

    public static SolidColorBrush Solid(string key) => Brush(key) as SolidColorBrush
        ?? new SolidColorBrush(Windows.UI.Color.FromArgb(255, 128, 128, 128));

    /// <summary>Ventana principal de la app (para el diálogo nativo de carpeta).</summary>
    public static Window? MainWindowInstance
    {
        get
        {
            Resolve();
            try { return _mainWindowProperty?.GetValue(null) as Window; }
            catch { return null; }
        }
    }

    public static void OnLanguageChanged(Action handler)
    {
        Resolve();
        lock (Sync)
        {
            LanguageHandlers.Add(handler);
            if (_languageHooked) return;
            try
            {
                var appAssembly = Application.Current?.GetType().Assembly;
                var i18n = appAssembly?.GetType(I18NTypeName, throwOnError: false);
                var languageChanged = i18n?.GetEvent("LanguageChanged", BindingFlags.Public | BindingFlags.Static);
                if (languageChanged == null) return;
                languageChanged.AddEventHandler(null, new Action(() =>
                {
                    Action[] snapshot;
                    lock (Sync) snapshot = LanguageHandlers.ToArray();
                    foreach (var callback in snapshot) callback();
                }));
                _languageHooked = true;
            }
            catch { }
        }
    }
}
