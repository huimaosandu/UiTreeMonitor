// 目标定位：进程/窗口枚举 + 鼠标捕获
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;

namespace UiTreeMonitor.Core.Targeting;

/// <summary>一个可监控的目标窗口。</summary>
public sealed record TargetWindow(int ProcessId, IntPtr Handle, string ProcessName, string Title, int Left = 0, int Top = 0, int Width = 0, int Height = 0)
{
    public override string ToString() => $"{ProcessName} [{ProcessId}] — {Title}";
}

public static class WindowEnumerator
{
    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);
    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll")]
    private static extern int GetWindowTextLength(IntPtr hWnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, System.Text.StringBuilder lpString, int nMaxCount);
    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);
    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    /// <summary>枚举所有可见、有标题、有有效尺寸的顶层窗口。</summary>
    public static IReadOnlyList<TargetWindow> EnumerateWindows()
    {
        var result = new List<TargetWindow>();
        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd)) return true;
            int len = GetWindowTextLength(hwnd);
            if (len <= 0) return true; // 无标题的窗口不纳入
            GetWindowRect(hwnd, out var r);
            if (r.Right - r.Left <= 0 || r.Bottom - r.Top <= 0) return true;

            var sb = new System.Text.StringBuilder(len + 1);
            GetWindowText(hwnd, sb, sb.Capacity);
            GetWindowThreadProcessId(hwnd, out uint pid);

            string procName = "?";
            try { procName = Process.GetProcessById((int)pid).ProcessName; }
            catch { /* 进程可能已退出 */ }

            result.Add(new TargetWindow((int)pid, hwnd, procName, sb.ToString(), r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top));
            return true;
        }, IntPtr.Zero);
        return result;
    }

    /// <summary>枚举某进程的可见顶层窗（只要句柄与几何，不取标题/进程名）。
    /// ★ 全程零跨进程消息：IsWindowVisible/GetWindowThreadProcessId/GetWindowRect 读的是
    ///   窗口缓存数据，不向目标窗口投递消息；而 EnumerateWindows 用的 GetWindowText 对
    ///   其他进程窗口是同步 SendMessage(WM_GETTEXT)，目标 UI 线程 busy 时调用方被冻住
    ///   （2026-12-23 慢轮根因：截图每拍宿主窗解析全桌面问一遍标题，实测 avg16.7ms max159ms）。
    ///   高频路径（截图宿主窗解析）必须走本方法，EnumerateWindows 只留给交互路径。</summary>
    public static IReadOnlyList<(IntPtr Handle, int Left, int Top, int Width, int Height)> EnumerateWindowRects(uint pid)
    {
        if (pid == 0) return Array.Empty<(IntPtr, int, int, int, int)>();
        var result = new List<(IntPtr Handle, int Left, int Top, int Width, int Height)>();
        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd)) return true;
            GetWindowThreadProcessId(hwnd, out uint wpid);
            if (wpid != pid) return true;
            GetWindowRect(hwnd, out var r);
            if (r.Right - r.Left <= 0 || r.Bottom - r.Top <= 0) return true;
            result.Add((hwnd, r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top));
            return true;
        }, IntPtr.Zero);
        return result;
    }

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    /// <summary>截图宿主窗拒绝时的诊断（冷路径，仅在 fail-closed 抛异常前调用）：逐窗列出该 pid
    /// 可见顶层窗的矩形与最小化态，让拒绝消息能自己区分"目标全部最小化"（最常见：用户把目标
    /// 最小化后 UIA 读值/树遍历照常，唯独包容判定落空，2026-12-23 17:56 实踩）与"矩形真不落窗"。</summary>
    public static string DescribeHostCandidates(uint pid, System.Drawing.Rectangle elRect)
    {
        var cands = EnumerateWindowRects(pid);
        if (cands.Count == 0)
            return $"spec pid {pid} 下无可见顶层窗（进程可能已退出）";
        var allIconic = cands.All(w => IsIconic(w.Handle));
        if (allIconic)
            return $"该进程全部 {cands.Count} 个顶层窗均已最小化——最小化窗口无可渲染内容，元素矩形 ({elRect.Left},{elRect.Top},{elRect.Right},{elRect.Bottom}) 落不进任何窗，恢复目标窗口后重跑";
        return "可见顶层窗：" + string.Join("；", cands.Select(w =>
            $"hwnd {w.Handle} rect({w.Left},{w.Top},{w.Left + w.Width},{w.Top + w.Height}){(IsIconic(w.Handle) ? "[已最小化]" : "")}"))
            + $"；元素矩形 ({elRect.Left},{elRect.Top},{elRect.Right},{elRect.Bottom}) 未落入其中任何一个";
    }

    /// <summary>按句柄构造窗口信息（不经过枚举过滤）。EnumerateWindows 的"无标题不纳入"过滤
    /// 会把 Shell_TrayWnd（任务栏无标题）等窗口排除——观察捕获"点在谁身上抓谁"按点命中这类
    /// 窗口后，从这里兜底构造（2026-12-22：任务栏悬停抓树抓成 Progman 桌面的根因）。</summary>
    public static TargetWindow? FromHandle(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || !IsWindowVisible(hwnd)) return null;
        if (!GetWindowRect(hwnd, out var r)) return null;
        if (r.Right - r.Left <= 0 || r.Bottom - r.Top <= 0) return null;
        GetWindowThreadProcessId(hwnd, out uint pid);
        if (pid == 0) return null;
        var len = GetWindowTextLength(hwnd);
        var sb = new System.Text.StringBuilder(len + 1);
        GetWindowText(hwnd, sb, sb.Capacity);
        string procName = "?";
        try { procName = Process.GetProcessById((int)pid).ProcessName; }
        catch { /* 进程可能已退出 */ }
        return new TargetWindow((int)pid, hwnd, procName, sb.ToString(), r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT lpPoint);

    /// <summary>当前光标屏幕坐标（物理像素）。抓树完成后用它校验"鼠标是否还停在捕获的那个元素上"，
    /// 避免树加载完把高亮补到一个用户早已离开的元素上。</summary>
    public static (int X, int Y)? GetCursorPosition()
    {
        try
        {
            return GetCursorPos(out var p) ? (p.X, p.Y) : null;
        }
        catch { return null; }
    }
}
