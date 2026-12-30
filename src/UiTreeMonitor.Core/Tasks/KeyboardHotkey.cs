// 键盘快捷键触发（TriggerSources.Key，20261230）：组合文本解析 + 全局按下检测的单源。
// 检测走 GetAsyncKeyState（全局异步键态——应用后台/无焦点也能响应），不做 RegisterHotKey
// （避免与宿主自身热键/其他软件冲突，也不需要消息泵）；上升沿由 Runner 的 GenCondState 维护。
// 解析结果按组合文本缓存（触发器每 50ms 轮询一次 IsDown，避免反复重解析）。
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace UiTreeMonitor.Core.Tasks;

public static class KeyboardHotkey
{
    // 修饰键：文本 → VK（Ctrl/Shift/Alt 与 Win 左右键不分——VK_CONTROL/VK_SHIFT/VK_MENU 任一侧按下即成立）
    private static readonly Dictionary<string, ushort> Modifiers = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Ctrl"] = 0x11, ["Control"] = 0x11,
        ["Shift"] = 0x10,
        ["Alt"] = 0x12,
        ["Win"] = 0x5B, ["Windows"] = 0x5B,
    };

    // 主键：别名 →（VK，规范名）。字母 A-Z / 数字 0-9 / F1-F24 按模式解析，不进本表。
    private static readonly Dictionary<string, (ushort Vk, string Canon)> Keys = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Space"] = (0x20, "Space"), ["Enter"] = (0x0D, "Enter"), ["Return"] = (0x0D, "Enter"),
        ["Esc"] = (0x1B, "Esc"), ["Escape"] = (0x1B, "Esc"), ["Tab"] = (0x09, "Tab"),
        ["Backspace"] = (0x08, "Backspace"), ["Delete"] = (0x2E, "Delete"), ["Del"] = (0x2E, "Delete"),
        ["Insert"] = (0x2D, "Insert"), ["Home"] = (0x24, "Home"), ["End"] = (0x23, "End"),
        ["PageUp"] = (0x21, "PageUp"), ["PageDown"] = (0x22, "PageDown"), ["PgUp"] = (0x21, "PageUp"), ["PgDn"] = (0x22, "PageDown"),
        ["Up"] = (0x26, "Up"), ["Down"] = (0x28, "Down"), ["Left"] = (0x25, "Left"), ["Right"] = (0x27, "Right"),
        ["Num0"] = (0x60, "Num0"), ["Num1"] = (0x61, "Num1"), ["Num2"] = (0x62, "Num2"), ["Num3"] = (0x63, "Num3"),
        ["Num4"] = (0x64, "Num4"), ["Num5"] = (0x65, "Num5"), ["Num6"] = (0x66, "Num6"), ["Num7"] = (0x67, "Num7"),
        ["Num8"] = (0x68, "Num8"), ["Num9"] = (0x69, "Num9"),
        ["Num+"] = (0x6B, "Num+"), ["Num-"] = (0x6D, "Num-"), ["Num*"] = (0x6A, "Num*"), ["Num/"] = (0x6F, "Num/"), ["Num."] = (0x6E, "Num."),
        ["Pause"] = (0x13, "Pause"), ["ScrollLock"] = (0x91, "ScrollLock"), ["CapsLock"] = (0x14, "CapsLock"),
    };

    private static readonly string[] ModifierOrder = { "Ctrl", "Shift", "Alt", "Win" };
    private static readonly ConcurrentDictionary<string, (ushort[]? Vks, string Canon, string Error)> ParseCache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>语法校验：null=合法；否则给一句话错误（保存弹窗直接展示）。</summary>
    public static string? Validate(string combo)
    {
        var err = Parse(combo).Error;
        return err.Length > 0 ? err : null;
    }

    /// <summary>规范文本（修饰键固定序 Ctrl+Shift+Alt+Win + 规范主键名；解析失败原样返回）。</summary>
    public static string Normalize(string combo) => Parse(combo).Canon is { Length: > 0 } c ? c : combo.Trim();

    /// <summary>组合当前是否全部按下（任一键态读取异常按"未按下"处理——键态不可得≠触发）。</summary>
    public static bool IsDown(string combo)
    {
        var vks = Parse(combo).Vks;
        if (vks is null) return false;
        foreach (var vk in vks)
            if ((GetAsyncKeyState(vk) & 0x8000) == 0) return false;
        return true;
    }

    private static (ushort[]? Vks, string Canon, string Error) Parse(string combo)
    {
        var key = combo ?? "";
        return ParseCache.GetOrAdd(key, static k =>
        {
            var parts = k.Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0) return ((ushort[]?)null, "", "快捷键为空：请按下或填写组合，如 Ctrl+Shift+1");
            var mods = new List<ushort>();
            ushort mainVk = 0;
            string canon = "";
            foreach (var part in parts)
            {
                if (Modifiers.TryGetValue(part, out var mvk))
                {
                    if (!mods.Contains(mvk)) mods.Add(mvk);
                    continue;
                }
                if (mainVk != 0)
                    return ((ushort[]?)null, "", $"'{part}' 和 '{canon}' 都是主键：一个组合只能有一个主键，其余须为修饰键 Ctrl / Shift / Alt / Win");
                var (vk, name, err) = ParseMain(part, k);
                if (err.Length > 0) return ((ushort[]?)null, "", err);
                mainVk = vk;
                canon = name;
            }
            if (mainVk == 0)
                return ((ushort[]?)null, "", $"快捷键缺少主键：'{k}' 只有修饰键——须含一个字母/数字/F键/常用键（如 Ctrl+Shift+1）");

            var vks = new ushort[mods.Count + 1];
            mods.CopyTo(vks);
            vks[^1] = mainVk;
            // 规范文本：修饰键按固定序排列（查 VK 反查名）+ 规范主键名
            var names = new List<string>();
            foreach (var name in ModifierOrder)
                if (mods.Contains(Modifiers[name])) names.Add(name);
            names.Add(canon);
            return (vks, string.Join("+", names), "");
        });
    }

    /// <summary>主键解析：A-Z / 0-9 / F1-F24 / 常用键别名表；不识别给一句话错误。</summary>
    private static (ushort Vk, string Canon, string Error) ParseMain(string main, string combo)
    {
        if (main.Length == 1 && char.IsAsciiLetter(main[0]))
            return ((ushort)char.ToUpperInvariant(main[0]), main.ToUpperInvariant(), "");
        if (main.Length == 1 && char.IsAsciiDigit(main[0]))
            return ((ushort)main[0], main, "");
        if (main.Length >= 2 && main[0] is 'F' or 'f' && int.TryParse(main[1..], out var fn) && fn is >= 1 and <= 24)
            return ((ushort)(0x70 + fn - 1), $"F{fn}", "");
        if (Keys.TryGetValue(main, out var hit))
            return (hit.Vk, hit.Canon, "");
        return (0, "", $"'{main}' 不是可识别的键：支持 A-Z / 0-9 / F1-F24 / Space·Enter·Esc·Tab·方向键 / Num0-9 等（点输入框直接按下组合可自动捕获）");
    }

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(ushort vKey);
}
