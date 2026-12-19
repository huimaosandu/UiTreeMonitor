using System.Drawing;
using UiTreeMonitor.Core.Uia;
using Xunit;

namespace UiTreeMonitor.Tests;

// 需要 Path/File/Directory/Guid（PersistFrame 落盘正负例）
using System.IO;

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

    // ==== CaptureFrame / PersistFrame（同步截图异步落盘拆分，2026-12-19 方案 B）====

    [Fact]
    public void PersistFrame_WhiteFrame_SavesPngFile()
    {
        var dir = Path.Combine(Path.GetTempPath(), "uitm-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            using var bmp = new Bitmap(32, 16, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(bmp)) { g.Clear(Color.White); }
            var file = Path.Combine(dir, "f-white.png");
            using var frame = new ScreenCapture.CaptureFrame((Bitmap)bmp.Clone(), file, DateTime.Now);

            var (ok, saved) = ScreenCapture.PersistFrame(frame);

            Assert.True(ok, saved);
            Assert.Equal(file, saved);
            Assert.True(File.Exists(file));
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public void PersistFrame_BlackFrame_RejectedAndNoFile()
    {
        // 黑帧判负与同步版 CaptureWindow 同口径：不落盘、返回"全黑"原因
        var dir = Path.Combine(Path.GetTempPath(), "uitm-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            using var bmp = new Bitmap(32, 16, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(bmp)) { g.Clear(Color.Black); }
            var file = Path.Combine(dir, "f-black.png");
            using var frame = new ScreenCapture.CaptureFrame((Bitmap)bmp.Clone(), file, DateTime.Now);

            var (ok, reason) = ScreenCapture.PersistFrame(frame);

            Assert.False(ok);
            Assert.Contains("全黑", reason);
            Assert.False(File.Exists(file));
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public void CaptureWindowFrame_InvalidInputs_FailBeforeCapture()
    {
        // 入参负例在预检段拒绝（不触 PrintWindow，无需真实窗口）
        var (f1, r1) = ScreenCapture.CaptureWindowFrame(IntPtr.Zero, new Rectangle(0, 0, 10, 10), Path.GetTempPath());
        Assert.Null(f1);
        Assert.Contains("句柄", r1);

        var (f2, r2) = ScreenCapture.CaptureWindowFrame((IntPtr)1, new Rectangle(0, 0, 0, 0), Path.GetTempPath());
        Assert.Null(f2);
        Assert.Contains("区域无效", r2);

        var (f3, r3) = ScreenCapture.CaptureWindowFrame((IntPtr)1, new Rectangle(0, 0, 10, 10), "  ");
        Assert.Null(f3);
        Assert.Contains("目录", r3);
    }
}
