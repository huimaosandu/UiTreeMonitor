// 效果探测 + 写后回读（回放契约重构方案 §6.3）：
// 动作发出去≠动作生效。语义步骤执行后必须用证据回答"界面真的变了吗"——
//   · 效果探测（点击/Invoke 类）：动作前抓元素状态指纹 + 目标进程可见顶层窗集合，
//     动作后短轮询比对；无任何变化 → 如实记账（语义通道记 note，幂等操作不是错）。
//   · 写后回读（Value/RangeValue/Toggle/ExpandCollapse 类）：动作后按写入的属性回读，
//     读不到 → write_unverified 失败（fail-closed，绝不盲打通过）；读到但不符 → write_mismatch 记账。
// 指纹归一：纯数字/空白归一（digits→#），防"500ms 计时器刷新读数"这类与动作无关的假变化。
// 纯逻辑（NormalizeText/Compare/PollForChange/WriteBackProperty/DecideWriteVerdict）与
// UIA 读取（Snapshot/ReadPatternValue）分离，前者可注入 fake reader 单测。
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Axe.Windows.Core.Bases;

namespace UiTreeMonitor.Core.Uia;

/// <summary>元素状态指纹（动作前后各采一份，供 Compare 比对）。读不到的属性记 null。</summary>
public sealed record ProbeSnapshot(
    string? Name,
    bool? IsEnabled,
    string? Value,
    string? ToggleState,
    string? ExpandState,
    int TopWindowCount,
    string WindowTitles);

/// <summary>写后回读的判定结论（纯逻辑可单测）。</summary>
public enum WriteVerdict
{
    /// <summary>回读值与期望相符（或状态已按预期切换）。</summary>
    Ok,
    /// <summary>超时读不回任何值：动作是否落盘无法证实 → fail-closed 失败。</summary>
    Unverified,
    /// <summary>读到了但与期望不符（或状态没切换）→ 执行成功但如实记账。</summary>
    Mismatch,
}

public static class EffectProbe
{
    // 效果探测：动作后短轮询（4×80ms ≈ 320ms），覆盖弹窗/菜单异步出现的典型延迟
    public const int ProbePollMs = 80;
    public const int ProbeMaxAttempts = 4;
    // 写后回读：目标处理键入/写值有延迟，窗口放宽（800ms / 60ms 轮询）
    public const int WriteBackTimeoutMs = 800;
    public const int WriteBackPollMs = 60;

    // ==== 纯逻辑（可单测） ====

    /// <summary>探测指纹归一：纯数字段→#、空白折叠。计时器读数（0.102757→0.112145）归一后相等，
    /// 不会把"与动作无关的周期刷新"当成点击效果。</summary>
    public static string NormalizeText(string? s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        var sb = new StringBuilder(s.Length);
        var digitRun = false;
        var spacePending = false;
        foreach (var c in s)
        {
            if (char.IsDigit(c)) { digitRun = true; spacePending = false; continue; }
            if (digitRun) { sb.Append('#'); digitRun = false; }
            if (char.IsWhiteSpace(c)) { spacePending = true; continue; }
            if (spacePending) { sb.Append(' '); spacePending = false; }
            sb.Append(c);
        }
        if (digitRun) sb.Append('#');
        return sb.ToString();
    }

    /// <summary>写后回读期望值归一：只折叠空白、去首尾——数字必须原样比
    /// （写 5 被用户改成 7，"###"=="###" 会漏报，数字不能归一）。</summary>
    public static string NormalizeWriteValue(string? s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        var sb = new StringBuilder(s.Length);
        var spacePending = false;
        foreach (var c in s.Trim())
        {
            if (char.IsWhiteSpace(c)) { spacePending = true; continue; }
            if (spacePending && sb.Length > 0) sb.Append(' ');
            spacePending = false;
            sb.Append(c);
        }
        return sb.ToString();
    }

    /// <summary>比对两份指纹：任一信号变化即 Changed（signals 列出变化的信号名，诊断用）。
    /// 一方采集不到（元素消失/窗口关闭）也算变化；两方都采集不到视为无证据（不算变化）。</summary>
    public static (bool Changed, string[] Signals) Compare(ProbeSnapshot? before, ProbeSnapshot? after)
    {
        if (before is null && after is null) return (false, Array.Empty<string>());
        if (before is null || after is null) return (true, new[] { "元素/窗口出现或消失" });

        var signals = new List<string>();
        if (NormalizeText(before.Name) != NormalizeText(after.Name)) signals.Add("Name");
        if (before.IsEnabled != after.IsEnabled) signals.Add("IsEnabled");
        if (NormalizeText(before.Value) != NormalizeText(after.Value)) signals.Add("Value");
        if (before.ToggleState != after.ToggleState) signals.Add("ToggleState");
        if (before.ExpandState != after.ExpandState) signals.Add("ExpandCollapseState");
        if (before.TopWindowCount != after.TopWindowCount) signals.Add($"顶层窗数量 {before.TopWindowCount}→{after.TopWindowCount}");
        if (NormalizeText(before.WindowTitles) != NormalizeText(after.WindowTitles)) signals.Add("顶层窗标题");
        return (signals.Count > 0, signals.ToArray());
    }

    /// <summary>短轮询等变化：每 pollMs 采一次指纹与基线比，命中即返回；attempts 次仍无变化返回 false。
    /// 取消请求即时退出（按无变化处理，由调用方决定是否还要记账）。</summary>
    public static (bool Changed, ProbeSnapshot? Last, string[] Signals) PollForChange(
        Func<ProbeSnapshot?> read, ProbeSnapshot? baseline, int pollMs, int maxAttempts, CancellationToken ct)
    {
        ProbeSnapshot? last = baseline;
        for (var i = 0; i < maxAttempts; i++)
        {
            if (ct.IsCancellationRequested) return (false, last, Array.Empty<string>());
            Thread.Sleep(pollMs);
            last = read();
            var (changed, signals) = Compare(baseline, last);
            if (changed) return (true, last, signals);
        }
        return (false, last, Array.Empty<string>());
    }

    /// <summary>动作→回读属性的映射（null=该动作不是"写入"，不做写后回读，走效果探测）。
    /// Value/RangeValue 的 SetValue 回读写入值；Toggle 回读 ToggleState；Expand/Collapse 回读展开态。</summary>
    public static string? WriteBackProperty(string patternName, string methodName) =>
        (patternName, methodName) switch
        {
            ("ValuePattern", "SetValue") => "Value",
            ("RangeValuePattern", "SetValue") => "RangeValue",
            ("TogglePattern", "Toggle") => "ToggleState",
            ("ExpandCollapsePattern", "Expand") or ("ExpandCollapsePattern", "Collapse") => "ExpandCollapseState",
            _ => null,
        };

    /// <summary>写后回读判定（纯逻辑）：期望值 null 表示状态切换类（Toggle/ExpandCollapse）——
    /// 回读值 ≠ 动作前基线 即 Ok；值类回读值与期望（写入值）全等（空白归一后）才 Ok。</summary>
    public static (WriteVerdict Verdict, string Message) DecideWriteVerdict(
        string property, string? expected, string? actual, string? preActionValue)
    {
        if (actual is null)
            return (WriteVerdict.Unverified, $"写后回读失败：{property} 在 {WriteBackTimeoutMs}ms 内读不回来（write_unverified）");

        if (expected is null)
        {
            // 状态切换类：与动作前基线比（回放现场的起始态=录制时起始态，录制时存的是动作后状态）
            if (NormalizeWriteValue(actual) == NormalizeWriteValue(preActionValue))
                return (WriteVerdict.Mismatch, $"写后回读：{property} 未变化（仍为 '{actual}'，期望切换）（write_mismatch）");
            return (WriteVerdict.Ok, $"写后回读：{property} '{preActionValue}'→'{actual}' ✓");
        }

        if (NormalizeWriteValue(actual) != NormalizeWriteValue(expected))
            return (WriteVerdict.Mismatch, $"写后回读：期望 '{expected}' 实际 '{actual}'（写后被改？）（write_mismatch）");
        return (WriteVerdict.Ok, $"写后回读：{property}='{actual}' ✓");
    }

    // ==== UIA 读取（生产侧） ====

    /// <summary>采一份实时指纹：元素状态属性（每个独立容错）+ 目标进程可见顶层窗集合。
    /// el=null（解析失败）返回 null——Compare 把"一方采集不到"当变化信号。</summary>
    public static ProbeSnapshot? Snapshot(A11yElement? el, uint pid)
    {
        if (el is null) return null;
        string? name = null, value = null, toggle = null, expand = null;
        bool? enabled = null;
        try { name = el.Name; } catch { /* 元素已失效 */ }
        try { enabled = el.IsEnabled; } catch { }
        value = ReadPatternValue(el, "Value");
        toggle = ReadPatternValue(el, "ToggleState");
        expand = ReadPatternValue(el, "ExpandCollapseState");
        var (count, titles) = TopWindowsOfPid(pid);
        return new ProbeSnapshot(name, enabled, value, toggle, expand, count, titles);
    }

    /// <summary>从元素 Patterns 中取属性值（"Value"→ValuePattern.Value 等便捷名，或 "Pattern.Prop" 全名）。
    /// 触发器（RecordingTaskRunner.TryReadProperty）与效果探测共用这一个实现。</summary>
    public static string? ReadPatternValue(A11yElement el, string property)
    {
        try
        {
            if (el.Patterns is null) return null;
            foreach (var p in el.Patterns)
            {
                if (p.Properties is null || p.Properties.Count == 0) continue;
                foreach (var pp in p.Properties)
                {
                    var full = $"{p.Name}.{pp.Name}";
                    if (string.Equals(pp.Name, property, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(full, property, StringComparison.OrdinalIgnoreCase)
                        || (property == "Value" && full is "ValuePattern.Value" or "LegacyIAccessiblePattern.Value")
                        || (property == "RangeValue" && full == "RangeValuePattern.Value")
                        || (property == "ToggleState" && full == "TogglePattern.ToggleState")
                        || (property == "ExpandCollapseState" && full == "ExpandCollapsePattern.ExpandCollapseState"))
                        return StripNodeValueDisplay(pp.NodeValue);
                }
            }
            return null;
        }
        catch { return null; }
    }

    /// <summary>Axe.Windows 属性的 NodeValue 是展示格式（如 `Value = "42.500000"`、`ToggleState = On(1)`），
    /// 写后回读要与写入参数（裸值）比对，必须剥掉 `属性名 = ` 前缀、引号和枚举 `(n)` 后缀。
    /// 没有 ` = ` 的（本来就是裸值）原样返回。</summary>
    public static string? StripNodeValueDisplay(string? nodeValue)
    {
        if (nodeValue is null) return null;
        var v = nodeValue;
        var eq = v.IndexOf(" = ", StringComparison.Ordinal);
        if (eq >= 0) v = v[(eq + 3)..];
        v = v.Trim();
        if (v.Length >= 2 && v[0] == '"' && v[^1] == '"') v = v[1..^1];
        // 枚举后缀：On(1) / Expanded(0) → On / Expanded
        var paren = v.LastIndexOf('(');
        if (paren > 0 && v.EndsWith(")") && v[(paren + 1)..^1].All(char.IsDigit))
            v = v[..paren];
        return v;
    }

    /// <summary>目标进程当前可见顶层窗（数量 + 标题拼接）：弹窗打开/关闭是最硬的点击效果信号。
    /// 枚举失败按 (0,"") 算（比对两侧一致，不产生假信号）。</summary>
    public static (int Count, string Titles) TopWindowsOfPid(uint pid)
    {
        if (pid == 0) return (0, "");
        var titles = new List<string>();
        try
        {
            EnumWindows((h, _) =>
            {
                try
                {
                    if (!IsWindowVisible(h)) return true;
                    GetWindowThreadProcessId(h, out var owner);
                    if (owner != pid) return true;
                    var sb = new StringBuilder(256);
                    if (GetWindowText(h, sb, sb.Capacity) > 0) titles.Add(sb.ToString());
                }
                catch { /* 单窗失败不影响枚举 */ }
                return true;
            }, IntPtr.Zero);
        }
        catch { return (0, ""); }
        titles.Sort(StringComparer.Ordinal); // 枚举顺序不定，排序后拼接才可比
        return (titles.Count, string.Join("\n", titles));
    }

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc cb, IntPtr lp);
    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hwnd, StringBuilder text, int count);
    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hwnd);
    private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lp);
}
