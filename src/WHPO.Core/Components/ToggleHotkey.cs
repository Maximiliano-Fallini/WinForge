using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using WHPO.Core.Services.Interfaces;

namespace WHPO.Core.Components;

/// <summary>
/// Atajo global para activar o desactivar un componente. Usa un hilo propio que
/// muestrea las teclas (mismo criterio que MacroHotkeys): sigue vivo aunque el
/// componente esté desactivado, lee el estado actual de settings en cada pulsación
/// y guarda el nuevo estado antes de avisar al componente.
/// </summary>
public sealed class ToggleHotkey : IDisposable
{
    public const int ModAlt = 0x1;
    public const int ModCtrl = 0x2;
    public const int ModShift = 0x4;
    public const int ModWin = 0x8;

    private readonly ISettingsService _settings;
    private readonly ILoggingService? _logging;
    private readonly string _label;
    private readonly string _enabledKey;
    private readonly bool _defaultEnabled;
    private readonly string _vkKey;
    private readonly string _modsKey;
    private readonly Action<bool> _applyEnabled;
    private readonly object _lock = new();

    private Thread? _thread;
    private volatile bool _stop;
    private volatile bool _armPending;
    private volatile int _vk;
    private volatile int _mods;

    public ToggleHotkey(ISettingsService settings, ILoggingService? logging, string label,
        string enabledKey, bool defaultEnabled, string vkKey, string modsKey, Action<bool> applyEnabled)
    {
        _settings = settings;
        _logging = logging;
        _label = label;
        _enabledKey = enabledKey;
        _defaultEnabled = defaultEnabled;
        _vkKey = vkKey;
        _modsKey = modsKey;
        _applyEnabled = applyEnabled;
        try
        {
            _vk = settings.Get(vkKey, 0);
            _mods = settings.Get(modsKey, 0);
        }
        catch
        {
            _vk = 0;
            _mods = 0;
        }
    }

    /// <summary>El atajo cambió el estado. Se dispara en el hilo del vigilante.</summary>
    public event Action<bool>? StateChanged;

    public int Vk => _vk;
    public int Mods => _mods;

    public bool IsEnabled
    {
        get
        {
            try { return _settings.Get(_enabledKey, _defaultEnabled); }
            catch { return _defaultEnabled; }
        }
    }

    public void EnsureStarted()
    {
        if (_thread != null && _thread.IsAlive && !_stop) return;
        lock (_lock)
        {
            if (_thread != null && _thread.IsAlive && !_stop) return;
            _stop = false;
            _armPending = true;
            _thread = new Thread(Loop) { IsBackground = true, Name = $"WinForge{_label}ToggleHotkey" };
            _thread.Start();
        }
    }

    /// <summary>
    /// Guarda el atajo. Queda pendiente de "armar" hasta que se suelten las teclas:
    /// si no, la misma pulsación que lo asigna lo dispararía en el acto.
    /// </summary>
    public void SetHotkey(int vk, int mods)
    {
        _armPending = true;
        _vk = vk;
        _mods = mods;
        try
        {
            _settings.Set(_vkKey, vk);
            _settings.Set(_modsKey, mods);
            _settings.Save();
        }
        catch (Exception ex)
        {
            _logging?.LogWarning($"{_label}: no se pudo guardar el atajo de activación: {ex.Message}");
        }
    }

    public void ClearHotkey() => SetHotkey(0, 0);

    public void Stop() => _stop = true;

    public void Dispose() => Stop();

    private void Loop()
    {
        bool was = false;
        while (!_stop)
        {
            int vk = _vk;
            int mods = _mods;
            if (vk == 0)
            {
                was = false;
                _armPending = false;
                Thread.Sleep(150);
                continue;
            }

            bool down = HotkeyDown(vk, mods);
            if (_armPending)
            {
                was = down;
                if (!down) _armPending = false;
                Thread.Sleep(50);
                continue;
            }

            if (down && !was)
            {
                try
                {
                    bool next = !IsEnabled;
                    try
                    {
                        _settings.Set(_enabledKey, next);
                        _settings.Save();
                    }
                    catch (Exception ex)
                    {
                        _logging?.LogWarning($"{_label}: no se pudo guardar el estado: {ex.Message}");
                    }
                    try { _applyEnabled(next); }
                    catch (Exception ex) { _logging?.LogWarning($"{_label}: atajo de activación: {ex.Message}"); }
                    try { StateChanged?.Invoke(next); }
                    catch (Exception ex) { _logging?.LogWarning($"{_label}: aviso de atajo de activación: {ex.Message}"); }
                }
                catch (Exception ex)
                {
                    _logging?.LogWarning($"{_label}: atajo de activación: {ex.Message}");
                }
            }
            was = down;
            Thread.Sleep(50);
        }
    }

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    private static bool IsDown(int vk) => (GetAsyncKeyState(vk) & 0x8000) != 0;

    /// <summary>
    /// La combinación se considera presionada cuando la tecla está abajo Y los
    /// modificadores coinciden exactamente (mismo criterio que MacroHotkeys).
    /// </summary>
    private static bool HotkeyDown(int vk, int mods)
    {
        if (!IsDown(vk)) return false;
        bool ok = true;
        ok &= (mods & ModCtrl) != 0 ? IsDown(0x11) : !IsDown(0x11);
        ok &= (mods & ModShift) != 0 ? IsDown(0x10) : !IsDown(0x10);
        ok &= (mods & ModAlt) != 0 ? IsDown(0x12) : !IsDown(0x12);
        ok &= (mods & ModWin) != 0 ? (IsDown(0x5B) || IsDown(0x5C)) : (!IsDown(0x5B) && !IsDown(0x5C));
        return ok;
    }
}

/// <summary>Nombres legibles y teclas capturables para los atajos de activación.</summary>
public static class HotkeyText
{
    public static string Label(int vk, int mods, Func<string, string>? translate = null)
    {
        if (vk <= 0) return T(translate, "Sin atajo");
        var parts = new List<string>();
        if ((mods & ToggleHotkey.ModAlt) != 0) parts.Add(T(translate, "Alt"));
        if ((mods & ToggleHotkey.ModCtrl) != 0) parts.Add(T(translate, "Ctrl"));
        if ((mods & ToggleHotkey.ModShift) != 0) parts.Add(T(translate, "Shift"));
        if ((mods & ToggleHotkey.ModWin) != 0) parts.Add(T(translate, "Win"));
        parts.Add(KeyName(vk, translate));
        return string.Join(" + ", parts);
    }

    public static string KeyName(int vk, Func<string, string>? translate = null)
    {
        if (vk >= 0x41 && vk <= 0x5A) return ((char)vk).ToString();
        if (vk >= 0x30 && vk <= 0x39) return ((char)vk).ToString();
        if (vk >= 0x60 && vk <= 0x69) return "Num " + (vk - 0x60);
        if (vk >= 0x70 && vk <= 0x87) return "F" + (vk - 0x70 + 1);
        return vk switch
        {
            0x08 => T(translate, "Retroceso"),
            0x09 => "Tab",
            0x0D => "Enter",
            0x13 => T(translate, "Pausa"),
            0x14 => T(translate, "Bloq Mayús"),
            0x1B => "Esc",
            0x20 => T(translate, "Espacio"),
            0x21 => T(translate, "Re Pág"),
            0x22 => T(translate, "Av Pág"),
            0x23 => T(translate, "Fin"),
            0x24 => T(translate, "Inicio"),
            0x25 => "←",
            0x26 => "↑",
            0x27 => "→",
            0x28 => "↓",
            0x2C => T(translate, "Impr Pant"),
            0x2D => "Insert",
            0x2E => T(translate, "Supr"),
            0x5D => T(translate, "Menú"),
            0x6A => "Num *",
            0x6B => "Num +",
            0x6D => "Num -",
            0x6E => "Num .",
            0x6F => "Num /",
            0x90 => T(translate, "Bloq Num"),
            0x91 => T(translate, "Bloq Despl"),
            0xBA => ";",
            0xBB => "=",
            0xBC => ",",
            0xBD => "-",
            0xBE => ".",
            0xBF => "/",
            0xC0 => "`",
            0xDB => "[",
            0xDC => "\\",
            0xDD => "]",
            0xDE => "'",
            _ => string.Format(T(translate, "Tecla {0}"), vk)
        };
    }

    public static bool IsModifierKey(int vk) => vk is 0x10 or 0x11 or 0x12 or 0x5B or 0x5C;

    /// <summary>Teclas capturables (sin modificadores sueltos ni Esc).</summary>
    public static readonly int[] CaptureCandidates = BuildCaptureCandidates();

    private static int[] BuildCaptureCandidates()
    {
        var list = new List<int>();
        for (int vk = 0x08; vk <= 0x92; vk++)
        {
            if (vk is 0x0A or 0x0B or 0x0C or 0x0E or 0x0F or 0x1B) continue;
            if (IsModifierKey(vk)) continue;
            list.Add(vk);
        }
        for (int vk = 0xBA; vk <= 0xDE; vk++) list.Add(vk);
        return list.Distinct().OrderBy(v => v).ToArray();
    }

    private static string T(Func<string, string>? translate, string source) =>
        translate?.Invoke(source) ?? source;
}
