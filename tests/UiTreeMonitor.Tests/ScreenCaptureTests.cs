using System.Drawing;
using UiTreeMonitor.Core.Uia;
using Xunit;

namespace UiTreeMonitor.Tests;

/// <summary>截图验黑采样单测（2026-12-19 窗口内容离屏捕获改造）：
/// 全黑帧（GPU 窗口 PrintWindow 假成功产物）必须落在判黑阈值内，正常亮度帧必须远离阈值。</summary>
public class ScreenCaptureTests
{
    [Fact]
    public void SampleBrightness_AllBlack_BelowBothThresholds()
    {
        // PrintWindow 在 GPU 直出窗口上会"成功"返回全黑图——采样结果必须触发判黑
        using var bmp = new Bitmap(64, 64, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp)) { g.Clear(Color.Black); }

        var (mean, darkRatio) = ScreenCapture.SampleBrightness(bmp);

        Assert.True(mean < ScreenCapture.BlackMeanThreshold, $"mean={mean}");
        Assert.True(darkRatio >= ScreenCapture.BlackRatioThreshold, $"darkRatio={darkRatio}");
    }

    [Fact]
    public void SampleBrightness_WhiteImage_FarAboveThresholds()
    {
        using var bmp = new Bitmap(64, 64, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp)) { g.Clear(Color.White); }

        var (mean, darkRatio) = ScreenCapture.SampleBrightness(bmp);

        Assert.True(mean > ScreenCapture.BlackMeanThreshold * 10, $"mean={mean}");
        Assert.True(darkRatio < ScreenCapture.BlackRatioThreshold * 0.1, $"darkRatio={darkRatio}");
    }

    [Fact]
    public void SampleBrightness_GrayImage_MeanAroundGrayValue()
    {
        // 中灰 128：远高于黑图阈值（不误杀暗色主题界面），黑占比为 0
        using var bmp = new Bitmap(32, 32, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp)) { g.Clear(Color.FromArgb(128, 128, 128)); }

        var (mean, darkRatio) = ScreenCapture.SampleBrightness(bmp);

        Assert.InRange(mean, 120, 136);
        Assert.Equal(0, darkRatio);
    }
}
