using System;
using System.Collections.Generic;
using System.Text;

namespace MiaoWu.Core.ComputerUse
{
    /// <summary>
    /// 全局停止快捷键的解析与格式化。<c>RegisterHotKey</c> 的修饰键位值与这里一致：
    /// Alt=1、Ctrl=2、Shift=4、Win=8。默认 <c>Ctrl+Alt+Shift+Q</c>。
    /// </summary>
    public static class ComputerUseHotkey
    {
        public const uint ModAlt = 1;
        public const uint ModControl = 2;
        public const uint ModShift = 4;
        public const uint ModWin = 8;

        private static readonly Dictionary<string, uint> ModifierNames =
            new Dictionary<string, uint>(StringComparer.OrdinalIgnoreCase)
            {
                { "alt", ModAlt },
                { "ctrl", ModControl },
                { "control", ModControl },
                { "shift", ModShift },
                { "win", ModWin },
                { "windows", ModWin }
            };

        private static readonly Dictionary<string, uint> KeyNames =
            new Dictionary<string, uint>(StringComparer.OrdinalIgnoreCase)
            {
                { "enter", 0x0D },
                { "return", 0x0D },
                { "space", 0x20 },
                { "tab", 0x09 },
                { "esc", 0x1B },
                { "escape", 0x1B },
                { "pause", 0x13 },
                { "printscreen", 0x2C }
            };

        /// <summary>解析 <c>Ctrl+Alt+Shift+Q</c> 这类文本；失败返回 false 并给出中文原因。</summary>
        public static bool TryParse(string text, out ComputerUseHotkeyGesture gesture, out string error)
        {
            gesture = null;
            error = null;
            if (string.IsNullOrWhiteSpace(text))
            {
                error = "快捷键不能为空。";
                return false;
            }

            uint modifiers = 0;
            string keyName = null;
            string[] parts = text.Split(new[] { '+', '-' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2)
            {
                error = "快捷键至少要有一个修饰键和一个普通键。";
                return false;
            }

            foreach (string raw in parts)
            {
                string part = raw.Trim();
                if (part.Length == 0)
                {
                    continue;
                }

                uint modifier;
                if (ModifierNames.TryGetValue(part, out modifier))
                {
                    modifiers |= modifier;
                }
                else if (keyName == null)
                {
                    keyName = part;
                }
                else
                {
                    error = "快捷键里只能有一个普通键。";
                    return false;
                }
            }

            if (modifiers == 0 || string.IsNullOrWhiteSpace(keyName))
            {
                error = "快捷键至少要有一个修饰键和一个普通键。";
                return false;
            }

            uint virtualKey;
            if (!TryParseKey(keyName, out virtualKey))
            {
                error = "不认识的按键：" + keyName;
                return false;
            }

            // 系统保留组合不能被注册，也不应允许用户绑定（Ctrl+Alt+Del / Win+L）。
            if ((virtualKey == 0x2E && (modifiers & (ModControl | ModAlt)) == (ModControl | ModAlt))
                || (virtualKey == 0x4C && (modifiers & ModWin) != 0))
            {
                error = "这个组合被系统保留，请换一个。";
                return false;
            }

            gesture = new ComputerUseHotkeyGesture(modifiers, virtualKey, Format(modifiers, virtualKey));
            return true;
        }

        public static bool TryParse(string text, out ComputerUseHotkeyGesture gesture)
        {
            string error;
            return TryParse(text, out gesture, out error);
        }

        public static string Format(uint modifiers, uint virtualKey)
        {
            var builder = new StringBuilder();
            if ((modifiers & ModControl) != 0)
            {
                builder.Append("Ctrl+");
            }

            if ((modifiers & ModAlt) != 0)
            {
                builder.Append("Alt+");
            }

            if ((modifiers & ModShift) != 0)
            {
                builder.Append("Shift+");
            }

            if ((modifiers & ModWin) != 0)
            {
                builder.Append("Win+");
            }

            builder.Append(KeyText(virtualKey));
            return builder.ToString();
        }

        /// <summary>默认快捷键文本；配置为空或损坏时回落。</summary>
        public static string NormalizeOrDefault(string text)
        {
            ComputerUseHotkeyGesture gesture;
            return TryParse(text, out gesture) ? gesture.Display : ComputerUseSettings.HotkeyDefault;
        }

        private static bool TryParseKey(string name, out uint virtualKey)
        {
            virtualKey = 0;
            string value = (name ?? string.Empty).Trim();
            if (value.Length == 0)
            {
                return false;
            }

            uint known;
            if (KeyNames.TryGetValue(value, out known))
            {
                virtualKey = known;
                return true;
            }

            if (value.Length == 1)
            {
                char character = char.ToUpperInvariant(value[0]);
                if (character >= 'A' && character <= 'Z')
                {
                    virtualKey = (uint)(0x41 + (character - 'A'));
                    return true;
                }

                if (character >= '0' && character <= '9')
                {
                    virtualKey = (uint)(0x30 + (character - '0'));
                    return true;
                }
            }

            if ((value[0] == 'F' || value[0] == 'f')
                && int.TryParse(value.Substring(1), out int function)
                && function >= 1
                && function <= 24)
            {
                virtualKey = (uint)(0x70 + function - 1);
                return true;
            }

            return false;
        }

        private static string KeyText(uint virtualKey)
        {
            if (virtualKey >= 0x41 && virtualKey <= 0x5A)
            {
                return ((char)virtualKey).ToString();
            }

            if (virtualKey >= 0x30 && virtualKey <= 0x39)
            {
                return ((char)virtualKey).ToString();
            }

            if (virtualKey >= 0x70 && virtualKey <= 0x87)
            {
                return "F" + (virtualKey - 0x70 + 1);
            }

            switch (virtualKey)
            {
                case 0x0D: return "Enter";
                case 0x20: return "Space";
                case 0x09: return "Tab";
                case 0x1B: return "Esc";
                case 0x13: return "Pause";
                case 0x2C: return "PrintScreen";
                default: return "0x" + virtualKey.ToString("X2");
            }
        }
    }

    /// <summary>一个可注册的全局快捷键。</summary>
    public sealed class ComputerUseHotkeyGesture
    {
        public ComputerUseHotkeyGesture(uint modifiers, uint virtualKey, string display)
        {
            Modifiers = modifiers;
            VirtualKey = virtualKey;
            Display = display ?? string.Empty;
        }

        public uint Modifiers { get; }

        public uint VirtualKey { get; }

        public string Display { get; }
    }
}
