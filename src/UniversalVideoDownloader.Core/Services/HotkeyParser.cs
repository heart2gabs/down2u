using UniversalVideoDownloader.Core.Enums;
using UniversalVideoDownloader.Core.Models;

namespace UniversalVideoDownloader.Core.Services;

/// <summary>
/// Parses, formats, validates, and detects internal/OS conflicts for global Win32 hotkeys.
/// </summary>
public static class HotkeyParser
{
    public const int VkPrintScreen = 0x2C;
    public const int VkEscape = 0x1B;

    private static readonly Dictionary<int, string> KeyDisplayNames = new()
    {
        [0x2C] = "PrintScreen",
        [0x2D] = "Insert",
        [0x2E] = "Delete",
        [0x24] = "Home",
        [0x23] = "End",
        [0x21] = "PageUp",
        [0x22] = "PageDown",
        [0x20] = "Space",
        [0x09] = "Tab",
        [0x0D] = "Enter",
        [0x08] = "Backspace",
        [0x13] = "Pause",
        [0x91] = "ScrollLock",
        [0x25] = "Left",
        [0x26] = "Up",
        [0x27] = "Right",
        [0x28] = "Down",
        [0xBA] = ";",
        [0xBB] = "=",
        [0xBC] = ",",
        [0xBD] = "-",
        [0xBE] = ".",
        [0xBF] = "/",
        [0xC0] = "`",
        [0xDB] = "[",
        [0xDC] = "\\",
        [0xDD] = "]",
        [0xDE] = "'"
    };

    private static readonly Dictionary<string, int> NameToVk;

    static HotkeyParser()
    {
        NameToVk = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in KeyDisplayNames)
            NameToVk[kv.Value] = kv.Key;

        NameToVk["PrtSc"] = VkPrintScreen;
        NameToVk["PrtScn"] = VkPrintScreen;
        NameToVk["Snapshot"] = VkPrintScreen;
        NameToVk["Print Screen"] = VkPrintScreen;

        for (var c = 'A'; c <= 'Z'; c++)
            NameToVk[c.ToString()] = c;
        for (var c = '0'; c <= '9'; c++)
            NameToVk[c.ToString()] = c;
        for (var f = 1; f <= 24; f++)
            NameToVk[$"F{f}"] = 0x6F + f; // VK_F1 = 0x70
    }

    public static string FormatKeyName(int virtualKey)
    {
        if (virtualKey <= 0)
            return string.Empty;
        if (KeyDisplayNames.TryGetValue(virtualKey, out var named))
            return named;
        if (virtualKey is >= 0x41 and <= 0x5A)
            return ((char)virtualKey).ToString();
        if (virtualKey is >= 0x30 and <= 0x39)
            return ((char)virtualKey).ToString();
        if (virtualKey is >= 0x70 and <= 0x87)
            return $"F{virtualKey - 0x6F}";
        return $"0x{virtualKey:X2}";
    }

    public static string FormatBinding(HotkeyBinding? binding)
    {
        if (binding is null || binding.VirtualKey <= 0)
            return string.Empty;

        var parts = new List<string>(4);
        if (binding.Modifiers.HasFlag(HotkeyModifiers.Control)) parts.Add("Ctrl");
        if (binding.Modifiers.HasFlag(HotkeyModifiers.Shift)) parts.Add("Shift");
        if (binding.Modifiers.HasFlag(HotkeyModifiers.Alt)) parts.Add("Alt");
        if (binding.Modifiers.HasFlag(HotkeyModifiers.Win)) parts.Add("Win");
        parts.Add(FormatKeyName(binding.VirtualKey));
        return string.Join(" + ", parts);
    }

    public static bool TryParse(string? raw, HotkeyAction action, out HotkeyBinding binding)
    {
        binding = new HotkeyBinding { Action = action, Enabled = false };
        if (string.IsNullOrWhiteSpace(raw))
            return false;

        var tokens = raw.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (tokens.Length == 0)
            return false;

        var modifiers = HotkeyModifiers.None;
        var vk = 0;

        foreach (var token in tokens)
        {
            if (token.Equals("Ctrl", StringComparison.OrdinalIgnoreCase) ||
                token.Equals("Control", StringComparison.OrdinalIgnoreCase))
            {
                modifiers |= HotkeyModifiers.Control;
            }
            else if (token.Equals("Shift", StringComparison.OrdinalIgnoreCase))
            {
                modifiers |= HotkeyModifiers.Shift;
            }
            else if (token.Equals("Alt", StringComparison.OrdinalIgnoreCase))
            {
                modifiers |= HotkeyModifiers.Alt;
            }
            else if (token.Equals("Win", StringComparison.OrdinalIgnoreCase) ||
                     token.Equals("Windows", StringComparison.OrdinalIgnoreCase))
            {
                modifiers |= HotkeyModifiers.Win;
            }
            else if (NameToVk.TryGetValue(token, out var parsedVk))
            {
                if (vk != 0)
                    return false; // Multiple primary keys not allowed
                vk = parsedVk;
            }
            else
            {
                return false;
            }
        }

        if (!IsValidCombination(modifiers, vk))
            return false;

        binding = new HotkeyBinding
        {
            Action = action,
            Modifiers = modifiers,
            VirtualKey = vk,
            Enabled = true
        };
        return true;
    }

    /// <summary>
    /// Ensures the hotkey won't hijack plain typing keys. Plain single keys are only allowed
    /// for dedicated capture/function keys (PrintScreen, F1..F24, Pause, ScrollLock).
    /// </summary>
    public static bool IsValidCombination(HotkeyModifiers modifiers, int virtualKey)
    {
        if (virtualKey <= 0 || virtualKey == VkEscape)
            return false;

        // Modifier keys themselves cannot be the main virtual key
        if (virtualKey is 0x10 or 0x11 or 0x12 or 0x5B or 0x5C or 0xA0 or 0xA1 or 0xA2 or 0xA3 or 0xA4 or 0xA5)
            return false;

        if (modifiers == HotkeyModifiers.None)
        {
            return virtualKey == VkPrintScreen ||
                   virtualKey is >= 0x70 and <= 0x87 || // F1..F24
                   virtualKey is 0x13 or 0x91;          // Pause / ScrollLock
        }

        return true;
    }

    public static bool IsPrintScreenKey(HotkeyBinding? binding) =>
        binding is not null && binding.VirtualKey == VkPrintScreen;

    public static IReadOnlyList<(HotkeyAction First, HotkeyAction Second)> FindDuplicateBindings(
        IEnumerable<HotkeyBinding> bindings)
    {
        var duplicates = new List<(HotkeyAction, HotkeyAction)>();
        var seen = new Dictionary<(HotkeyModifiers, int), HotkeyAction>();
        foreach (var b in bindings)
        {
            if (!b.Enabled || b.VirtualKey <= 0)
                continue;

            var key = (b.Modifiers, b.VirtualKey);
            if (seen.TryGetValue(key, out var existing))
                duplicates.Add((existing, b.Action));
            else
                seen[key] = b.Action;
        }
        return duplicates;
    }

    public static List<HotkeyBinding> NormalizeBindings(IEnumerable<HotkeyBinding>? raw)
    {
        var defaults = CaptureSettings.CreateDefaultHotkeys();
        if (raw is null)
            return defaults;

        var byAction = new Dictionary<HotkeyAction, HotkeyBinding>();
        foreach (var item in raw)
        {
            if (item is null || !Enum.IsDefined(item.Action))
                continue;
            if (item.Enabled && !IsValidCombination(item.Modifiers, item.VirtualKey))
                continue;
            byAction[item.Action] = item.Clone();
        }

        var result = new List<HotkeyBinding>(defaults.Count);
        foreach (var def in defaults)
        {
            result.Add(byAction.TryGetValue(def.Action, out var custom) ? custom : def);
        }
        return result;
    }
}
