// InputHookCore 纯逻辑单测：双击判定（时间窗+距离窗）与 CaptureOptions 默认值（双击/滚轮默认开启）。
// 钩子线程/系统调用不进单测（IsDoubleClick 设计为纯函数正是为了这里）。
using UiTreeMonitor.Core.Uia;

namespace UiTreeMonitor.Tests;

public class InputHookTests
{
    // 系统默认参考值：双击时间 500ms，判定矩形 4x4（半宽/半高=2px）
    private const int TimeMs = 500;
    private const int HalfW = 2;
    private const int HalfH = 2;

    [Fact]
    public void SameSpotWithinTimeWindow_IsDouble()
    {
        Assert.True(InputHookCore.IsDoubleClick(1000, 100, 100, 700, 100, 100, TimeMs, HalfW, HalfH));
    }

    [Fact]
    public void BoundaryInterval_IsDouble_ExactlyAtLimit()
    {
        // 恰好等于时间窗上限（500ms 差）仍算双击（<= 判定）
        Assert.True(InputHookCore.IsDoubleClick(1200, 100, 100, 700, 100, 100, TimeMs, HalfW, HalfH));
    }

    [Fact]
    public void BeyondTimeWindow_NotDouble()
    {
        Assert.False(InputHookCore.IsDoubleClick(1201, 100, 100, 700, 100, 100, TimeMs, HalfW, HalfH));
    }

    [Fact]
    public void BeyondDistanceWindow_NotDouble()
    {
        // 半宽 2px：横向偏 3px 超窗（系统判定矩形边界外）
        Assert.False(InputHookCore.IsDoubleClick(1000, 103, 100, 700, 100, 100, TimeMs, HalfW, HalfH));
        // 纵向偏 3px 同理
        Assert.False(InputHookCore.IsDoubleClick(1000, 100, 97, 700, 100, 100, TimeMs, HalfW, HalfH));
    }

    [Fact]
    public void AtDistanceBoundary_IsDouble()
    {
        Assert.True(InputHookCore.IsDoubleClick(1000, 102, 100, 700, 100, 100, TimeMs, HalfW, HalfH));
        Assert.True(InputHookCore.IsDoubleClick(1000, 100, 98, 700, 100, 100, TimeMs, HalfW, HalfH));
    }

    [Fact]
    public void NoPreviousPress_NotDouble()
    {
        // lastTick=0 = 无上一次按下（第一击/双击后的第三击重置），绝不判双击
        Assert.False(InputHookCore.IsDoubleClick(1000, 100, 100, 0, 100, 100, TimeMs, HalfW, HalfH));
    }

    [Fact]
    public void ClockBackward_NotDouble()
    {
        // nowTick < lastTick（时钟回拨/乱序）不判双击，宁可漏一击也不误判
        Assert.False(InputHookCore.IsDoubleClick(600, 100, 100, 700, 100, 100, TimeMs, HalfW, HalfH));
    }

    [Fact]
    public void ZeroWindow_DisablesDoubleDetection()
    {
        // maxIntervalMs=0（系统双击时间窗被关到最小）：任何 >0ms 间隔都不判双击（同拍 0ms 差仍成立——与 <= 语义一致）
        Assert.False(InputHookCore.IsDoubleClick(1001, 100, 100, 1000, 100, 100, 0, HalfW, HalfH));
    }

    [Fact]
    public void CaptureOptions_DoubleAndWheel_DefaultOn()
    {
        var opt = new CaptureOptions();
        Assert.True(opt.MouseDouble);
        Assert.True(opt.MouseWheel);
        // 显式关闭可关闭
        var off = opt with { MouseDouble = false, MouseWheel = false };
        Assert.False(off.MouseDouble);
        Assert.False(off.MouseWheel);
    }
}
