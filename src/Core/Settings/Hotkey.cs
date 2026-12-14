namespace LiltSpace.Core.Settings;

/// <summary>Win32 RegisterHotKey の MOD_* 定数と同一の値。</summary>
[Flags]
public enum HotkeyModifiers : uint
{
    None = 0,
    Alt = 0x1,
    Control = 0x2,
    Shift = 0x4,
    Win = 0x8,
}

public sealed record Hotkey(HotkeyModifiers Modifiers, uint VirtualKey, string Text)
{
    private const uint VkF12 = 0x7B;

    private static readonly Dictionary<string, HotkeyModifiers> ModifierNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ctrl"] = HotkeyModifiers.Control,
        ["control"] = HotkeyModifiers.Control,
        ["alt"] = HotkeyModifiers.Alt,
        ["shift"] = HotkeyModifiers.Shift,
        ["win"] = HotkeyModifiers.Win,
    };

    private static readonly Dictionary<string, uint> KeyNames = BuildKeyNames();

    private static readonly Dictionary<string, string> ArrowDisplayNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["left"] = "←",
        ["up"] = "↑",
        ["right"] = "→",
        ["down"] = "↓",
    };

    private static Dictionary<string, uint> BuildKeyNames()
    {
        var d = new Dictionary<string, uint>(StringComparer.OrdinalIgnoreCase)
        {
            ["left"] = 0x25,
            ["←"] = 0x25,
            ["up"] = 0x26,
            ["↑"] = 0x26,
            ["right"] = 0x27,
            ["→"] = 0x27,
            ["down"] = 0x28,
            ["↓"] = 0x28,
            ["space"] = 0x20,
            ["pageup"] = 0x21,
            ["pagedown"] = 0x22,
            ["end"] = 0x23,
            ["home"] = 0x24,
        };
        for (var ch = 'A'; ch <= 'Z'; ch++)
        {
            d[ch.ToString()] = (uint)ch;
        }
        for (var digit = 0; digit <= 9; digit++)
        {
            d[digit.ToString()] = (uint)(0x30 + digit);
        }
        for (var f = 1; f <= 24; f++)
        {
            d[$"F{f}"] = (uint)(0x70 + f - 1);
        }
        return d;
    }

    public string DisplayText => FormatDisplay(Text);

    public static string FormatDisplay(string? text)
    {
        var raw = (text ?? "").Trim();
        if (raw.Length == 0)
        {
            return "";
        }
        var parts = raw.Split('+').Select(p => p.Trim()).Where(p => p.Length > 0).ToArray();
        if (parts.Length == 0)
        {
            return "";
        }
        if (ArrowDisplayNames.TryGetValue(parts[^1], out var arrow))
        {
            parts[^1] = arrow;
        }
        return string.Join("+", parts);
    }

    public static bool TryParse(string? text, out Hotkey? hotkey, out string? error)
    {
        hotkey = null;
        error = null;
        var raw = text ?? "";
        var parts = raw.Split('+').Select(p => p.Trim()).ToArray();
        if (parts.Length < 2 || parts.Any(p => p.Length == 0))
        {
            error = $"\"{text}\" は「修飾キー+キー」の形ではありません（例: Ctrl+Alt+Left）";
            return false;
        }

        var mods = HotkeyModifiers.None;
        for (var i = 0; i < parts.Length - 1; i++)
        {
            if (!ModifierNames.TryGetValue(parts[i], out var mod))
            {
                error = $"\"{parts[i]}\" は修飾キーではありません（Ctrl / Alt / Shift / Win）";
                return false;
            }
            mods |= mod;
        }

        var keyName = parts[^1];
        if (!KeyNames.TryGetValue(keyName, out var vk))
        {
            error = $"\"{keyName}\" は使えないキーです";
            return false;
        }
        if (vk == VkF12)
        {
            error = "F12 はデバッガー用に予約されているため使えません";
            return false;
        }

        hotkey = new Hotkey(mods, vk, raw.Trim());
        return true;
    }

    public static bool TryFromModifiersAndVk(HotkeyModifiers modifiers, uint vk, out Hotkey? hotkey, out string? error)
    {
        hotkey = null;
        error = null;
        if (modifiers == HotkeyModifiers.None)
        {
            error = "修飾キー（Ctrl / Alt / Shift / Win）を 1 つ以上組み合わせてください";
            return false;
        }
        if (vk == VkF12)
        {
            error = "F12 はデバッガー用に予約されているため使えません";
            return false;
        }

        var keyName = VkToCanonicalName(vk);
        if (keyName is null)
        {
            error = "このキーはショートカットに割り当てできません";
            return false;
        }

        var parts = new List<string>(5);
        if (modifiers.HasFlag(HotkeyModifiers.Control)) parts.Add("Ctrl");
        if (modifiers.HasFlag(HotkeyModifiers.Alt)) parts.Add("Alt");
        if (modifiers.HasFlag(HotkeyModifiers.Shift)) parts.Add("Shift");
        if (modifiers.HasFlag(HotkeyModifiers.Win)) parts.Add("Win");
        parts.Add(keyName);
        hotkey = new Hotkey(modifiers, vk, string.Join("+", parts));
        return true;
    }

    private static string? VkToCanonicalName(uint vk) => vk switch
    {
        0x25 => "Left",
        0x26 => "Up",
        0x27 => "Right",
        0x28 => "Down",
        0x20 => "Space",
        0x21 => "PageUp",
        0x22 => "PageDown",
        0x23 => "End",
        0x24 => "Home",
        >= 0x30 and <= 0x39 => ((char)vk).ToString(),
        >= 0x41 and <= 0x5A => ((char)vk).ToString(),
        >= 0x70 and <= 0x87 => $"F{vk - 0x70 + 1}",
        _ => null,
    };
}
