namespace Zeus.Core;

/// <summary>
/// Names of keyboard and mouse chords for /hotkeys: "Ctrl+Q", "Alt+3", "F1", "Num5", "Mouse4",
/// "Ctrl+Mouse1". Built from Windows virtual-key codes by the desktop hooks; ASCII only.
/// </summary>
public static class HotkeyNames
{
    /// <summary>Keys that never become a hotkey on their own (modifiers) or that the game needs (Enter, Escape).</summary>
    public static bool Ignored(int vk) => vk is 0x10 or 0x11 or 0x12 or >= 0xA0 and <= 0xA5 or 0x5B or 0x5C or 0x14 or 0x90 or 0x91 or 0x0D or 0x1B;

    /// <summary>Esc alone: cancels a hotkey being set; never a hotkey itself.</summary>
    public const string Cancel = "Esc";

    public static string? Key(int vk, bool ctrl, bool alt, bool shift)
    {
        if (vk == 0x1B && !ctrl && !alt && !shift) return Cancel;
        if (Ignored(vk)) return null;
        string? name = vk switch
        {
            >= 0x41 and <= 0x5A => ((char)vk).ToString(),
            >= 0x30 and <= 0x39 => ((char)vk).ToString(),
            >= 0x70 and <= 0x87 => "F" + (vk - 0x6F),
            >= 0x60 and <= 0x69 => "Num" + (vk - 0x60),
            0x6A => "Num*", 0x6B => "Num+", 0x6D => "Num-", 0x6E => "Num.", 0x6F => "Num/",
            0x08 => "Backspace", 0x09 => "Tab", 0x20 => "Space",
            0x21 => "PageUp", 0x22 => "PageDown", 0x23 => "End", 0x24 => "Home",
            0x25 => "Left", 0x26 => "Up", 0x27 => "Right", 0x28 => "Down",
            0x2D => "Insert", 0x2E => "Delete", 0x13 => "Pause", 0x2C => "PrintScreen",
            0xBA => "OEM1", 0xBB => "=", 0xBC => ",", 0xBD => "-", 0xBE => ".", 0xBF => "OEM2",
            0xC0 => "OEM3", 0xDB => "OEM4", 0xDC => "OEM5", 0xDD => "OEM6", 0xDE => "OEM7", 0xE2 => "OEM102",
            _ => null,
        };
        return name == null ? null : Chord(name, ctrl, alt, shift);
    }

    /// <summary>Mouse button 1-5 (left, right, middle, back, forward). A plain left or right click, and
    /// Shift + left click (pathfinding), are the game's own and never hotkeys.</summary>
    public static string? Mouse(int button, bool ctrl, bool alt, bool shift)
    {
        if (button is < 1 or > 5) return null;
        if (button <= 2 && !ctrl && !alt && !(shift && button == 2)) return null;
        return Chord("Mouse" + button, ctrl, alt, shift);
    }

    private static string Chord(string name, bool ctrl, bool alt, bool shift) =>
        (ctrl ? "Ctrl+" : "") + (alt ? "Alt+" : "") + (shift ? "Shift+" : "") + name;

    /// <summary>A single letter, digit or Space with no Ctrl/Alt: it also fires while typing in chat.</summary>
    public static bool TypesInChat(string chord)
    {
        if (chord.Contains("Ctrl+") || chord.Contains("Alt+")) return false;
        string bare = chord.StartsWith("Shift+") ? chord[6..] : chord;
        return bare.Length == 1 || bare.StartsWith("OEM") || bare is "Space" or "Backspace" or "Tab" || bare.StartsWith("Num") && !bare.StartsWith("Num.");
    }
}
