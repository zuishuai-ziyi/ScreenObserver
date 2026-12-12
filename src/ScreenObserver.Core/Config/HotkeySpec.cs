using System.Globalization;
using ScreenObserver.Core.Interop;

namespace ScreenObserver.Core.Config;

/// <summary>
/// Parses hotkey specs like "Ctrl+Alt+Shift+F9" into Win32 modifier flags + virtual key.
/// Shared by the App hotkey listener and the soctl doctor conflict probe.
/// </summary>
public static class HotkeySpec
{
    /// <summary>Parse a spec. Key token: F1..F24, A..Z, 0..9, or a name from <see cref="VkMap"/>.</summary>
    public static bool TryParse(string? spec, out uint mods, out uint vk)
    {
        mods = 0;
        vk = 0;
        if (string.IsNullOrWhiteSpace(spec)) return false;

        var keyToken = "";
        foreach (var raw in spec.Split('+'))
        {
            var token = raw.Trim();
            if (token.Length == 0) continue;
            if (token.Equals("Ctrl", StringComparison.OrdinalIgnoreCase) ||
                token.Equals("Control", StringComparison.OrdinalIgnoreCase))
            {
                mods |= NativeMethods.MOD_CONTROL;
            }
            else if (token.Equals("Alt", StringComparison.OrdinalIgnoreCase))
            {
                mods |= NativeMethods.MOD_ALT;
            }
            else if (token.Equals("Shift", StringComparison.OrdinalIgnoreCase))
            {
                mods |= NativeMethods.MOD_SHIFT;
            }
            else if (token.Equals("Win", StringComparison.OrdinalIgnoreCase) ||
                     token.Equals("Meta", StringComparison.OrdinalIgnoreCase))
            {
                mods |= NativeMethods.MOD_WIN;
            }
            else if (keyToken.Length == 0)
            {
                keyToken = token;
            }
            else
            {
                return false; // two non-modifier tokens
            }
        }

        if (keyToken.Length == 0 || mods == 0) return false;
        vk = KeyToVk(keyToken);
        return vk != 0;
    }

    /// <summary>Format back a spec (round-trips through <see cref="TryParse"/>).</summary>
    public static string Format(uint mods, uint vk)
    {
        var sb = new System.Text.StringBuilder();
        if ((mods & NativeMethods.MOD_CONTROL) != 0) sb.Append("Ctrl+");
        if ((mods & NativeMethods.MOD_ALT) != 0) sb.Append("Alt+");
        if ((mods & NativeMethods.MOD_SHIFT) != 0) sb.Append("Shift+");
        if ((mods & NativeMethods.MOD_WIN) != 0) sb.Append("Win+");
        sb.Append(VkToName(vk));
        return sb.ToString();
    }

    private static uint KeyToVk(string keyToken)
    {
        if (keyToken.Length == 1)
        {
            var c = keyToken[0];
            if (c is >= 'a' and <= 'z' or >= 'A' and <= 'Z') return (uint)char.ToUpperInvariant(c);
            if (c is >= '0' and <= '9') return c;
            return 0;
        }

        // F1..F24
        if (keyToken.Length >= 2 && (keyToken[0] is 'f' or 'F') &&
            int.TryParse(keyToken.AsSpan(1), NumberStyles.Integer, CultureInfo.InvariantCulture, out var fn) &&
            fn is >= 1 and <= 24)
        {
            return 0x70 + (uint)(fn - 1);
        }

        return VkMap.TryGetValue(keyToken.ToLowerInvariant(), out var vk) ? vk : 0;
    }

    private static string VkToName(uint vk) =>
        vk is >= 0x70 and <= 0x87 ? "F" + (vk - 0x70 + 1).ToString(CultureInfo.InvariantCulture)
        : vk is >= 0x41 and <= 0x5A ? ((char)vk).ToString(CultureInfo.InvariantCulture)
        : vk is >= 0x30 and <= 0x39 ? ((char)vk).ToString(CultureInfo.InvariantCulture)
        : VkMap.FirstOrDefault(kv => kv.Value == vk).Key ?? "vk" + vk.ToString(CultureInfo.InvariantCulture);

    private static readonly Dictionary<string, uint> VkMap = new(StringComparer.Ordinal)
    {
        ["space"] = 0x20,
        ["tab"] = 0x09,
        ["enter"] = 0x0D,
        ["return"] = 0x0D,
        ["back"] = 0x08,
        ["escape"] = 0x1B,
        ["esc"] = 0x1B,
        ["insert"] = 0x2D,
        ["delete"] = 0x2E,
        ["del"] = 0x2E,
        ["home"] = 0x24,
        ["end"] = 0x23,
        ["pageup"] = 0x21,
        ["pagedown"] = 0x22,
        ["prior"] = 0x21,
        ["next"] = 0x22,
        ["pause"] = 0x13,
        ["printscreen"] = 0x2C,
        ["prtsc"] = 0x2C,
        ["snapshot"] = 0x2C,
        ["apps"] = 0x5D,
        ["capslock"] = 0x14,
        ["numlock"] = 0x90,
        ["scrolllock"] = 0x91,
        ["plus"] = 0xBB,
        ["minus"] = 0xBD,
        ["left"] = 0x25,
        ["up"] = 0x26,
        ["right"] = 0x27,
        ["down"] = 0x28,
        ["numpad0"] = 0x60,
        ["numpad1"] = 0x61,
        ["numpad2"] = 0x62,
        ["numpad3"] = 0x63,
        ["numpad4"] = 0x64,
        ["numpad5"] = 0x65,
        ["numpad6"] = 0x66,
        ["numpad7"] = 0x67,
        ["numpad8"] = 0x68,
        ["numpad9"] = 0x69,
        ["numpadmultiply"] = 0x6A,
        ["numpadadd"] = 0x6B,
        ["numpadsubtract"] = 0x6D,
        ["numpaddecimal"] = 0x6E,
        ["numpaddivide"] = 0x6F,
    };
}
