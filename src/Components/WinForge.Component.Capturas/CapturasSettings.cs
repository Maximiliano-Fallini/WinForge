using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using WHPO.Core.Services.Interfaces;

namespace WinForge.Component.Capturas;

/// <summary>Configuración del componente, leída de las claves "capturas.*" de settings.</summary>
internal sealed class CapturasConfig
{
    public const int ModAlt = 0x1;
    public const int ModCtrl = 0x2;
    public const int ModShift = 0x4;
    public const int ModWin = 0x8;
    public const int VkPrintScreen = 0x2C;
    public const int VkF8 = 0x77;
    public const int VkF9 = 0x78;

    public bool Enabled { get; set; } = true;
    public int RegionVk { get; set; } = VkF8;
    public int RegionMods { get; set; } = 0;
    public int FullVk { get; set; } = VkF9;
    public int FullMods { get; set; } = 0;
    public bool IncludeCursor { get; set; }
    public string Format { get; set; } = "png";
    public int JpegQuality { get; set; } = 90;
    public string SaveFolder { get; set; } = "";
    public bool AutoCopy { get; set; } = true;
    public bool InstantAutoSave { get; set; } = true;
    public bool ShowToast { get; set; } = true;
    public string FullscreenMode { get; set; } = "all";

    public string EffectiveSaveFolder =>
        string.IsNullOrWhiteSpace(SaveFolder) ? DefaultSaveFolder : SaveFolder;

    public static string DefaultSaveFolder
    {
        get
        {
            var pictures = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
            if (string.IsNullOrWhiteSpace(pictures))
                pictures = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Pictures");
            return Path.Combine(pictures, "Capturas WinForge");
        }
    }

    public static CapturasConfig Load(ISettingsService s)
    {
        var c = new CapturasConfig();
        try
        {
            c.Enabled = s.Get("capturas.enabled", true);
            c.RegionVk = s.Get("capturas.regionVk", VkF8);
            c.RegionMods = s.Get("capturas.regionMods", 0);
            c.FullVk = s.Get("capturas.fullVk", VkF9);
            c.FullMods = s.Get("capturas.fullMods", 0);
            c.IncludeCursor = s.Get("capturas.includeCursor", false);
            c.Format = NormalizeFormat(s.Get("capturas.format", "png"));
            c.JpegQuality = Math.Clamp(s.Get("capturas.jpegQuality", 90), 1, 100);
            c.SaveFolder = s.Get("capturas.saveFolder", "") ?? "";
            c.AutoCopy = s.Get("capturas.autoCopy", true);
            c.InstantAutoSave = s.Get("capturas.instantAutoSave", true);
            c.ShowToast = s.Get("capturas.showToast", true);
            c.FullscreenMode = NormalizeMode(s.Get("capturas.fullscreenMode", "all"));
        }
        catch { }
        return c;
    }

    public static string NormalizeFormat(string? f) => (f ?? "").Trim().ToLowerInvariant() switch
    {
        "jpg" or "jpeg" => "jpg",
        "bmp" => "bmp",
        _ => "png"
    };

    public static string NormalizeMode(string? m) =>
        string.Equals(m, "monitor", StringComparison.OrdinalIgnoreCase) ? "monitor" : "all";

    public static string Extension(string format) => format switch
    {
        "jpg" => ".jpg",
        "bmp" => ".bmp",
        _ => ".png"
    };
}

/// <summary>Nombres legibles de atajos y teclas para la UI.</summary>
internal static class CapturasHotkeys
{
    public static string Label(int vk, int mods)
    {
        if (vk <= 0) return Bridge.T("Sin atajo");
        var parts = new List<string>();
        if ((mods & CapturasConfig.ModCtrl) != 0) parts.Add("Ctrl");
        if ((mods & CapturasConfig.ModAlt) != 0) parts.Add("Alt");
        if ((mods & CapturasConfig.ModShift) != 0) parts.Add("Shift");
        if ((mods & CapturasConfig.ModWin) != 0) parts.Add("Win");
        parts.Add(KeyName(vk));
        return string.Join(" + ", parts);
    }

    public static bool AllowsWithoutModifier(int vk) =>
        vk == CapturasConfig.VkPrintScreen // Impr Pant
        || (vk >= 0x70 && vk <= 0x87)    // F1..F24
        || vk is 0x13 or 0x2C or 0x90 or 0x91; // Pausa, Bloq Num, Bloq Despl

    public static string KeyName(int vk)
    {
        if (vk >= 0x41 && vk <= 0x5A) return ((char)vk).ToString();
        if (vk >= 0x30 && vk <= 0x39) return ((char)vk).ToString();
        if (vk >= 0x70 && vk <= 0x87) return "F" + (vk - 0x70 + 1);
        if (vk >= 0x60 && vk <= 0x69) return "Num " + (vk - 0x60);
        return vk switch
        {
            0x08 => Bridge.T("Retroceso"),
            0x09 => Bridge.T("Tab"),
            0x0D => Bridge.T("Enter"),
            0x20 => Bridge.T("Espacio"),
            0x21 => Bridge.T("Re Pág"),
            0x22 => Bridge.T("Av Pág"),
            0x23 => Bridge.T("Fin"),
            0x24 => Bridge.T("Inicio"),
            0x25 => "←",
            0x26 => "↑",
            0x27 => "→",
            0x28 => "↓",
            0x2C => Bridge.T("Impr Pant"),
            0x2D => Bridge.T("Insert"),
            0x2E => Bridge.T("Supr"),
            0x13 => Bridge.T("Pausa"),
            0x14 => Bridge.T("Bloq Mayús"),
            0x90 => Bridge.T("Bloq Num"),
            0x91 => Bridge.T("Bloq Despl"),
            0x5D => Bridge.T("Menú"),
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
            0x6A => "Num *",
            0x6B => "Num +",
            0x6D => "Num -",
            0x6E => "Num .",
            0x6F => "Num /",
            _ => Bridge.T("Tecla {0}", vk)
        };
    }

    public static bool IsModifierKey(int vk) => vk is 0x10 or 0x11 or 0x12 or 0x5B or 0x5C;

    /// <summary>Teclas que se pueden capturar en el diálogo de atajos (sin mouse ni modificadores solos).</summary>
    public static readonly int[] CaptureCandidates = BuildCandidates();

    private static int[] BuildCandidates()
    {
        var list = new List<int>();
        for (int vk = 0x08; vk <= 0x92; vk++)
        {
            if (vk is 0x0A or 0x0B or 0x0C or 0x0E or 0x0F or 0x1B) continue;
            if (IsModifierKey(vk)) continue;
            if (vk is 0x10 or 0x11 or 0x12 or 0x5B or 0x5C) continue;
            list.Add(vk);
        }
        for (int vk = 0xBA; vk <= 0xDE; vk++) list.Add(vk);
        return list.Distinct().OrderBy(v => v).ToArray();
    }
}
