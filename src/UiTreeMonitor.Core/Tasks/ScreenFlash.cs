// 截图步骤的用户交互感知（回放契约重构方案之外的需求，2026-12-18）：
// 回放不是黑箱——截图前把目标窗口调到前台，屏幕上圈出截图区域，停一小会儿再拍，
// 让用户看见"动作完成了、拍的是这块"。置前是纯 Win32（任意线程可调）；
// 高亮框本体是 WPF 窗口（App 注入回调，回放线程没有消息泵）。
using System;
using System.Runtime.InteropServices;

namespace UiTreeMonitor.Core.Tasks;

internal static class ScreenFlash
{
    /// <summary>高亮框默认停留时长：短了看不见、长了拖慢任务，1.5s 实测可感知。</summary>
    public const int FlashMs = 1500;

    private const int SW_RESTORE = 9;

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern IntPtr WindowFromPoint(POINT pt);

    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr hWnd, uint gaFlags);

    private const uint GA_ROOT = 2;

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    /// <summary>尽力把截图目标所在顶层窗口调到前台：优先用元素自带的 native hwnd，
    /// 拿不到就按矩形中心反查窗口根。最小化先还原。失败静默（回放主流程不被它拖死）。</summary>
    public static void BringTargetToFront(IntPtr nativeHwnd, System.Drawing.Rectangle rect)
    {
        try
        {
            var hwnd = nativeHwnd;
            if (hwnd == IntPtr.Zero && !rect.IsEmpty)
            {
                var root = GetAncestor(
                    WindowFromPoint(new POINT { X = rect.X + rect.Width / 2, Y = rect.Y + rect.Height / 2 }),
                    GA_ROOT);
                if (root != IntPtr.Zero) hwnd = root;
            }
            if (hwnd == IntPtr.Zero) return;
            if (IsIconic(hwnd)) ShowWindow(hwnd, SW_RESTORE);
            SetForegroundWindow(hwnd);
        }
        catch { /* 尽力而为：置前失败不阻断截图 */ }
    }
}
