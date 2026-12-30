// 事件通道 spec 生成回归（20261230 修复：v1 死格式 → v3 route=structure，回放端只认 v3）
using UiTreeMonitor.Core.Uia;
using Xunit;

namespace UiTreeMonitor.Tests;

public class EventListenerSpecTests
{
    [Fact]
    public void ComposeStructureSpec_ParsesAsV3WithRoute()
    {
        var spec = EventListenerCore.ComposeStructureSpec(
            proc: "Notepad", pid: 23048, title: "*123123 - Notepad",
            path: new[] { 0, 1, 3 }, sig: new[] { "dp.---.685", "xx.yyy.zzz", "ab.cde.fgh" },
            autoId: "", name: "文本编辑器", type: "Document", cls: "RichEditD2DPT", rect: "1968,207,2879,858");

        var f = SpecV2.Parse(spec);
        Assert.Equal("v3", f.Version);
        Assert.Equal("structure", f.Route);
        Assert.Equal("Notepad", f.Proc);
        Assert.Equal((uint)23048, f.Pid);
        Assert.NotNull(f.Path);
        Assert.Equal(new[] { 0, 1, 3 }, f.Path);
        Assert.NotNull(f.Sig);
        Assert.Equal(3, f.Sig!.Length);
        Assert.True(f.HasPathSig);
    }

    [Fact]
    public void ComposeStructureSpec_ChineseFieldsEscapedAndRoundTrip()
    {
        var spec = EventListenerCore.ComposeStructureSpec(
            proc: "", pid: 1, title: "无标题 - 记事本", path: new[] { 0 }, sig: new[] { "dp.---.685" },
            autoId: "", name: "文本编辑器", type: "Document", cls: "", rect: "");

        var f = SpecV2.Parse(spec);
        // Parse 内部 Uri.UnescapeDataString 还原中文
        Assert.Equal("无标题 - 记事本", f.Title);
        Assert.Equal("文本编辑器", f.Name);
        Assert.DoesNotContain("文本编辑器", spec); // 串里是转义形态
    }

    [Fact]
    public void ComposeStructureSpec_NoRidSegment()
    {
        // 20261222 拍板：rid 落盘即死数据，spec 不带 rid 段
        var spec = EventListenerCore.ComposeStructureSpec(
            "", 1, "t", new[] { 0 }, new[] { "dp" }, "aid", "n", "Document", "c", "1,2,3,4");
        Assert.DoesNotContain("rid=", spec);
    }
}
