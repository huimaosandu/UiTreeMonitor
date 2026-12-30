// 绝对坐标像素步 spec 编解码回归（20261230 拍板：窗口锚读不出→退化为纯位置点击）
using UiTreeMonitor.Core.Uia;
using Xunit;

namespace UiTreeMonitor.Tests;

public class PixelRouteAbsSpecTests
{
    [Fact]
    public void BuildAbsSpec_ContainsRouteTagAndCoords()
    {
        var spec = PixelRoute.BuildAbsSpec(2739, 1051);
        Assert.Contains(PixelRoute.AbsRouteTag, spec);
        Assert.Contains("at_abs=2739,1051", spec);
        Assert.StartsWith("spec:v3|", spec);
    }

    [Fact]
    public void TryParseAbsSpec_RoundTripsRecordingFormat()
    {
        var spec = PixelRoute.BuildAbsSpec(2739, 1051);
        var pt = PixelRoute.TryParseAbsSpec(spec);
        Assert.NotNull(pt);
        Assert.Equal(2739, pt!.Value.X);
        Assert.Equal(1051, pt!.Value.Y);
    }

    [Theory]
    [InlineData("")]                                  // 空
    [InlineData("spec:v3|route=pixels|at=10,20")]     // 窗口锚 spec：无 at_abs 段
    [InlineData("spec:v3|route=pixels-abs|at_abs=1")] // 坐标缺一半
    [InlineData("spec:v3|route=pixels-abs|at_abs=a,b")] // 非数字
    public void TryParseAbsSpec_InvalidFormats_ReturnNull(string spec)
    {
        Assert.Null(PixelRoute.TryParseAbsSpec(spec));
    }

    [Fact]
    public void NegativeCoordinates_RoundTrip()
    {
        // 虚拟屏坐标可为负（副屏在主屏左侧的布局）
        var spec = PixelRoute.BuildAbsSpec(-100, 500);
        var pt = PixelRoute.TryParseAbsSpec(spec);
        Assert.NotNull(pt);
        Assert.Equal(-100, pt!.Value.X);
        Assert.Equal(500, pt!.Value.Y);
    }

    [Fact]
    public void ShouldDegradeToBlind_LocatingFailuresOnly()
    {
        // 20261230 二次拍板：窗口定位失败降级盲点；尺寸/遮挡/最小化仍 fail-closed
        Assert.True(PixelRouteChecks.ShouldDegradeToBlind("window_not_found"));
        Assert.True(PixelRouteChecks.ShouldDegradeToBlind("window_ambiguous"));
        Assert.False(PixelRouteChecks.ShouldDegradeToBlind("window_occluded"));
        Assert.False(PixelRouteChecks.ShouldDegradeToBlind("anchor_drifted"));
        Assert.False(PixelRouteChecks.ShouldDegradeToBlind(null));
    }

    [Fact]
    public void RecordedAbsPoint_WinRectPlusOffset()
    {
        // 降级盲点 = 录制时窗口左上角 + 录制时相对偏移
        var f = new SpecFields
        {
            HasWinRect = true, WinLeft = 100, WinTop = 200, WinWidth = 800, WinHeight = 600,
            HasAt = true, AtX = 30, AtY = 40,
        };
        Assert.Equal((130, 240), PixelRouteChecks.RecordedAbsPoint(f));
    }
}
