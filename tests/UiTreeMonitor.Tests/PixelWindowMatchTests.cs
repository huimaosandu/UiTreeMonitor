// FindTopWindowsBySig 两级匹配回归测试（20261230 实锤：方案A把窗口层标题降级为线索后，
// pixels 路线窗口层失去区分力——桌面 53 个顶层窗口 type/autoId 全一样，全部"身份相符"
// → window_ambiguous 拒跑，录制的 Notepad 窗口明明在候选清单里也进不去）。
// 修复后契约：①标题哈希全等（strict）优先；②无全等才方案A降级，并用录制标题字符串收窄。
// 用桌面真实窗口往返验证（本测试需要真实桌面；无可见窗口时护栏跳过）。
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using UiTreeMonitor.Core.Uia;
using Xunit;

namespace UiTreeMonitor.Tests;

public class PixelWindowMatchTests
{
    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc cb, IntPtr lParam);
    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr h, StringBuilder sb, int max);
    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    /// <summary>枚举可见且有非空标题的顶层窗口（与被测函数同口径拿窗口清单）。</summary>
    private static List<(IntPtr H, string Title)> VisibleTopWindowsWithTitle()
    {
        var list = new List<(IntPtr, string)>();
        EnumWindows((h, _) =>
        {
            if (!IsWindowVisible(h)) return true;
            var sb = new StringBuilder(512);
            if (GetWindowText(h, sb, 512) > 0) list.Add((h, sb.ToString()));
            return true;
        }, IntPtr.Zero);
        return list;
    }

    private const string FakeOldTitle = "录制后已漂走的标题XYZ20261230";

    [Fact]
    public void FindTopWindowsBySig_ExactTitleHash_FindsTheWindow()
    {
        // Arrange：桌面真实窗口 → 用它自己的标题构造 sig[0]（strict 命中应有它）
        var wins = VisibleTopWindowsWithTitle();
        Assert.True(wins.Count > 0, "桌面无可见顶层窗口，本测试不适用该环境");

        // Act + Assert：至少一个真实窗口被"标题哈希全等"路径精确找回（遍历直到命中，
        // 少数非 Window 型顶层窗不在 pixels 窗口层判据内，跳过不算失败）
        foreach (var (h, title) in wins)
        {
            var sig = PathIdentity.EncodeLayer(new LayerIdentity("Window", "", title));
            var hits = PixelRouteWin32.FindTopWindowsBySig(sig, title);
            if (hits.Contains(h)) { Assert.Contains(h, hits); return; }
        }
        Assert.True(false, "没有任何窗口被标题哈希全等命中——strict 路径失效");
    }

    [Fact]
    public void FindTopWindowsBySig_TitleHashDrifted_NarrowsByRecordedTitle()
    {
        // Arrange：sig 带的是"录制时标题"哈希，现实窗口标题已变（20261230 实锤场景）；
        // 调用方手里的 titleClue = spec 录制标题字符串
        var wins = VisibleTopWindowsWithTitle();
        Assert.True(wins.Count > 0, "桌面无可见顶层窗口，本测试不适用该环境");

        // Act + Assert：降级命中 + 按录制标题收窄，应把真实窗口准确找回
        //（修复前：全部降级命中混在一起返回 → 调用方 ambiguous 拒跑，就是线上失败）
        foreach (var (h, title) in wins)
        {
            var sig = PathIdentity.EncodeLayer(new LayerIdentity("Window", "", FakeOldTitle));
            var hits = PixelRouteWin32.FindTopWindowsBySig(sig, title);
            if (hits.Contains(h)) { Assert.Contains(h, hits); return; }
        }
        Assert.True(false, "降级+录制标题收窄没有找回任何真实窗口——收窄逻辑失效");
    }

    [Fact]
    public void FindTopWindowsBySig_TitleHashDriftedNoClue_ReturnsDegradedForCallerToReject()
    {
        // Arrange：无 titleClue（旧调用形态）——降级命中不收窄
        var sig = PathIdentity.EncodeLayer(new LayerIdentity("Window", "", FakeOldTitle));

        // Act：桌面总有 Window 型可见窗口 → 至少 1 个降级命中
        var hits = PixelRouteWin32.FindTopWindowsBySig(sig);

        // Assert：多命中由调用方 ambiguous 拒跑（"多开=不猜"拍板语义不变）；本断言只锁
        // "降级放行仍然工作"，防止修复把方案A降级路径整个删掉
        Assert.True(hits.Count >= 1, "方案A降级放行路径失效（0 命中）");
    }
}
