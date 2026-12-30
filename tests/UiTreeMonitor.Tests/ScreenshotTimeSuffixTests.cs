using UiTreeMonitor.Core.Models;
using UiTreeMonitor.Core.Uia;
using Xunit;

namespace UiTreeMonitor.Tests;

/// <summary>截图文件名时间后缀（20261230）：勾选后自定义文件名每次运行追加 _时间戳（不覆盖）；
/// 不勾=固定名覆盖（旧行为）；文件名留空=强制时间戳命名（BuildFileName 既有语义，不在本 helper 内）。</summary>
public class ScreenshotTimeSuffixTests
{
    [Fact]
    public void WithSuffix_PngName_AppendsBeforeExtension()
    {
        var s = ScreenCapture.WithTimestampSuffix("shot.png");
        Assert.Matches(@"^shot_\d{8}_\d{6}\d{3}\.png$", s);
    }

    [Fact]
    public void WithSuffix_NoExtension_LeavesExtensionEmpty()
    {
        // 无扩展名：后缀插在词干后，.png 由 BuildFileName 既有链路补
        var s = ScreenCapture.WithTimestampSuffix("shot");
        Assert.Matches(@"^shot_\d{8}_\d{6}\d{3}$", s);
    }

    [Fact]
    public void WithSuffix_RelativeSubdirectory_PreservesDirectoryPart()
    {
        var s = ScreenCapture.WithTimestampSuffix("sub\\dir\\shot.png");
        Assert.StartsWith("sub\\dir\\shot_", s);
        Assert.EndsWith(".png", s);
    }

    [Fact]
    public void WithSuffix_EmptyName_ReturnsEmpty()
    {
        // 空名不走后缀（执行器对空名本就按"默认 img-时间戳"处理），helper 必须对空输入无操作
        Assert.Equal("", ScreenCapture.WithTimestampSuffix(""));
        Assert.Equal("", ScreenCapture.WithTimestampSuffix("   "));
    }

    [Fact]
    public void StepNode_AppendTime_DefaultTrue_AndClonePreserved()
    {
        var n = new StepNode { Kind = StepKinds.Screenshot };
        Assert.True(n.ScreenshotAppendTime); // 默认勾选（含旧任务反序列化缺字段=保持初始器值）

        n.ScreenshotAppendTime = false;
        var c = n.Clone();
        Assert.False(c.ScreenshotAppendTime); // 克隆漏字段=配置静默丢失（Clone 清单就近对照点）
    }
}
