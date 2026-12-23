// WindowEnumerator.EnumerateWindowRects 契约测试（2026-12-23 慢轮修复配套）：
// 零跨进程消息窄枚举——pid 过滤正确、几何有效、pid=0 直接空。
using System;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using UiTreeMonitor.Core.Targeting;
using Xunit;

namespace UiTreeMonitor.Tests;

public class WindowEnumeratorTests
{
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateWindowExW(int exStyle, string className, string windowName, int style,
        int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);
    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(IntPtr hWnd);

    private const int WS_OVERLAPPEDWINDOW = 0x00CF0000;
    private const int WS_VISIBLE = 0x10000000;

    [Fact]
    public void EnumerateWindowRects_PidZero_ReturnsEmpty()
    {
        Assert.Empty(WindowEnumerator.EnumerateWindowRects(0));
    }

    [Fact]
    public void DescribeHostCandidates_PidZero_SaysNoWindows()
    {
        Assert.Contains("无可见顶层窗",
            WindowEnumerator.DescribeHostCandidates(0, System.Drawing.Rectangle.Empty));
    }

    [Fact]
    public void DescribeHostCandidates_OwnProcess_ListsRectsAndElementRect()
    {
        var hwnd = CreateWindowExW(0, "STATIC", "UiTreeMonitorTests_DescribeHosts", WS_OVERLAPPEDWINDOW | WS_VISIBLE,
            10, 10, 300, 200, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        Assert.NotEqual(IntPtr.Zero, hwnd);
        try
        {
            var desc = WindowEnumerator.DescribeHostCandidates((uint)Environment.ProcessId,
                new System.Drawing.Rectangle(20, 30, 100, 50));
            Assert.Contains("元素矩形 (20,30,120,80)", desc); // 未落入 → 逐窗候选必须给出，供归因
            Assert.Contains("hwnd", desc);
        }
        finally
        {
            DestroyWindow(hwnd);
        }
    }

    [Fact]
    public void EnumerateWindowRects_FindsOwnVisibleWindow_WithValidRect()
    {
        // 本进程内建一个可见顶层窗（纯 user32，不依赖 WinForms/WPF；用完即毁）
        var hwnd = CreateWindowExW(0, "STATIC", "UiTreeMonitorTests_EnumRects", WS_OVERLAPPEDWINDOW | WS_VISIBLE,
            10, 10, 300, 200, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        Assert.NotEqual(IntPtr.Zero, hwnd);
        try
        {
            var pid = (uint)Environment.ProcessId;
            var hits = WindowEnumerator.EnumerateWindowRects(pid);
            var hit = hits.FirstOrDefault(w => w.Handle == hwnd);
            Assert.NotEqual(IntPtr.Zero, hit.Handle);
            Assert.Equal(300, hit.Width);
            Assert.Equal(200, hit.Height);
            Assert.All(hits, w => Assert.True(w.Width > 0 && w.Height > 0));
        }
        finally
        {
            DestroyWindow(hwnd);
        }
    }
}
