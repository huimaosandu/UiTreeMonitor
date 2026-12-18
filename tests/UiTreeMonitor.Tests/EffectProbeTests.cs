using System;
using System.Threading;
using UiTreeMonitor.Core.Uia;
using Xunit;

namespace UiTreeMonitor.Tests;

/// <summary>效果探测 + 写后回读的纯逻辑单测（回放契约重构方案 §6.3）：
/// 指纹归一防计时器假变化 / 比对信号 / 轮询 / 动作→回读属性映射 / 写后判定三态。</summary>
public class EffectProbeTests
{
    private static ProbeSnapshot Snap(
        string? name = "按钮", bool? enabled = true, string? value = null,
        string? toggle = null, string? expand = null,
        int windows = 1, string titles = "主窗口") =>
        new(name, enabled, value, toggle, expand, windows, titles);

    // ==== NormalizeText（指纹归一：数字→#、空白折叠）====

    [Fact]
    public void NormalizeText_DigitsCollapse_TimerRefresh_IsNoChange()
    {
        // 计时器每 500ms 刷随机读数：0.102757 → 0.112145，归一后必须相等（不算点击效果）
        Assert.Equal(EffectProbe.NormalizeText("0.102757"), EffectProbe.NormalizeText("0.112145"));
        Assert.Equal(EffectProbe.NormalizeText("深度 615.3μm 峰值 42"), EffectProbe.NormalizeText("深度 688.9μm 峰值 7"));
    }

    [Fact]
    public void NormalizeText_TextChange_StillDiffers()
    {
        Assert.NotEqual(EffectProbe.NormalizeText("输入数值…"), EffectProbe.NormalizeText("打开文件…"));
    }

    [Fact]
    public void NormalizeText_WhitespaceCollapses()
    {
        Assert.Equal(EffectProbe.NormalizeText("a  b"), EffectProbe.NormalizeText("a b"));
        Assert.Equal("", EffectProbe.NormalizeText(null));
        Assert.Equal("", EffectProbe.NormalizeText(""));
    }

    // ==== Compare ====

    [Fact]
    public void Compare_IdenticalSnapshots_NoChange()
    {
        var (changed, signals) = EffectProbe.Compare(Snap(), Snap());
        Assert.False(changed);
        Assert.Empty(signals);
    }

    [Fact]
    public void Compare_WindowCountChange_Detected_WithSignal()
    {
        // 点击"打开弹窗"按钮：顶层窗 1→2 是最硬的效果信号
        var (changed, signals) = EffectProbe.Compare(Snap(windows: 1), Snap(windows: 2, titles: "主窗口\n输入数值"));
        Assert.True(changed);
        Assert.Contains(signals, s => s.Contains("顶层窗数量"));
    }

    [Fact]
    public void Compare_ToggleStateChange_Detected()
    {
        var (changed, signals) = EffectProbe.Compare(Snap(toggle: "Off"), Snap(toggle: "On"));
        Assert.True(changed);
        Assert.Contains("ToggleState", signals);
    }

    [Fact]
    public void Compare_ValueDigitOnlyChange_NotDetected()
    {
        // 只有数字读数变了（计时器）→ 不算效果
        var (changed, _) = EffectProbe.Compare(Snap(value: "0.102757"), Snap(value: "0.112145"));
        Assert.False(changed);
    }

    [Fact]
    public void Compare_ElementVanished_IsChange()
    {
        // 点完按钮弹窗关闭、元素解析不到 → 一方采集不到也算变化
        var (changed, signals) = EffectProbe.Compare(Snap(), null);
        Assert.True(changed);
        Assert.NotEmpty(signals);

        // 两方都采集不到 → 无证据，不算变化
        var (changed2, _) = EffectProbe.Compare(null, null);
        Assert.False(changed2);
    }

    // ==== PollForChange ====

    [Fact]
    public void PollForChange_ChangeAppears_ReturnsTrue_Early()
    {
        var reads = 0;
        ProbeSnapshot? Read()
        {
            reads++;
            return reads <= 2 ? Snap() : Snap(windows: 2, titles: "主窗口\n新弹窗");
        }
        var (changed, last, signals) = EffectProbe.PollForChange(Read, Snap(), pollMs: 1, maxAttempts: 6, CancellationToken.None);
        Assert.True(changed);
        Assert.Equal(3, reads); // 第 3 次读到变化即停
        Assert.NotNull(last);
        Assert.NotEmpty(signals);
    }

    [Fact]
    public void PollForChange_NoChange_ExhaustsAttempts_ReturnsFalse()
    {
        var reads = 0;
        ProbeSnapshot? Read() { reads++; return Snap(); }
        var (changed, _, signals) = EffectProbe.PollForChange(Read, Snap(), pollMs: 1, maxAttempts: 4, CancellationToken.None);
        Assert.False(changed);
        Assert.Equal(4, reads);
        Assert.Empty(signals);
    }

    [Fact]
    public void PollForChange_CancellationRequested_StopsEarly()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var reads = 0;
        ProbeSnapshot? Read() { reads++; return Snap(); }
        var (changed, _, _) = EffectProbe.PollForChange(Read, Snap(), pollMs: 1, maxAttempts: 10, cts.Token);
        Assert.False(changed);
        Assert.Equal(0, reads); // 取消后一次都不读
    }

    // ==== WriteBackProperty（动作→回读属性映射）====

    [Fact]
    public void WriteBackProperty_MapsWriteActions()
    {
        Assert.Equal("Value", EffectProbe.WriteBackProperty("ValuePattern", "SetValue"));
        Assert.Equal("RangeValue", EffectProbe.WriteBackProperty("RangeValuePattern", "SetValue"));
        Assert.Equal("ToggleState", EffectProbe.WriteBackProperty("TogglePattern", "Toggle"));
        Assert.Equal("ExpandCollapseState", EffectProbe.WriteBackProperty("ExpandCollapsePattern", "Expand"));
        Assert.Equal("ExpandCollapseState", EffectProbe.WriteBackProperty("ExpandCollapsePattern", "Collapse"));

        // 非写类（点击/选择/输入模拟）→ null（走效果探测或不探测）
        Assert.Null(EffectProbe.WriteBackProperty("InvokePattern", "Invoke"));
        Assert.Null(EffectProbe.WriteBackProperty("SelectionItemPattern", "Select"));
        Assert.Null(EffectProbe.WriteBackProperty("Input_Mouse", "Click"));
        Assert.Null(EffectProbe.WriteBackProperty("ValuePattern", "GetValue"));
    }

    // ==== DecideWriteVerdict（写后判定三态）====

    [Fact]
    public void DecideWriteVerdict_ValueMatches_IsOk()
    {
        var (verdict, _) = EffectProbe.DecideWriteVerdict("Value", "42", "42", preActionValue: "0");
        Assert.Equal(WriteVerdict.Ok, verdict);
    }

    [Fact]
    public void DecideWriteVerdict_ValueMismatch_IsMismatch()
    {
        // 写 42 后被外部改成 45 → 执行成功保留，但如实记账
        var (verdict, msg) = EffectProbe.DecideWriteVerdict("Value", "42", "45", preActionValue: "0");
        Assert.Equal(WriteVerdict.Mismatch, verdict);
        Assert.Contains("write_mismatch", msg);
    }

    [Fact]
    public void DecideWriteVerdict_Unreadable_IsUnverified_FailClosed()
    {
        // 无 Value pattern 时 type 之后读不回来 → 失败（绝不盲打通过）
        var (verdict, msg) = EffectProbe.DecideWriteVerdict("Value", "42", null, preActionValue: "0");
        Assert.Equal(WriteVerdict.Unverified, verdict);
        Assert.Contains("write_unverified", msg);
    }

    [Fact]
    public void DecideWriteVerdict_ToggleSwitched_IsOk()
    {
        // 状态切换类：期望参数为 null，与动作前基线比——Off→On 即成功
        var (verdict, msg) = EffectProbe.DecideWriteVerdict("ToggleState", null, "On", preActionValue: "Off");
        Assert.Equal(WriteVerdict.Ok, verdict);
        Assert.Contains("→", msg);
    }

    [Fact]
    public void DecideWriteVerdict_ToggleNotSwitched_IsMismatch()
    {
        // Toggle 后状态没变（点了没反应）→ 记账而非盲打通过
        var (verdict, msg) = EffectProbe.DecideWriteVerdict("ToggleState", null, "Off", preActionValue: "Off");
        Assert.Equal(WriteVerdict.Mismatch, verdict);
        Assert.Contains("write_mismatch", msg);
    }

    // ==== NormalizeWriteValue（写后回读的值归一：数字不归一）====

    [Fact]
    public void NormalizeWriteValue_DigitsKept_SoTamperingDetectable()
    {
        Assert.Equal("42", EffectProbe.NormalizeWriteValue(" 42 "));
        Assert.NotEqual(EffectProbe.NormalizeWriteValue("42"), EffectProbe.NormalizeWriteValue("45"));
        Assert.Equal("a b", EffectProbe.NormalizeWriteValue("a  b"));
    }

    // ==== StripNodeValueDisplay（Axe.Windows NodeValue 展示格式 → 裸值）====

    [Fact]
    public void StripNodeValueDisplay_UnwrapsQuotedValue_SoWriteBackDoesNotFalseAlarm()
    {
        // 实测误报：Qt QDoubleSpinBox 回读 'Value = "42.500000"'，与写入参数 "42.500000" 比对
        // 不剥包装就判 write_mismatch（20261218_180153.log 18:04:15）
        Assert.Equal("42.500000", EffectProbe.StripNodeValueDisplay("Value = \"42.500000\""));
    }

    [Fact]
    public void StripNodeValueDisplay_StripsEnumSuffix_AndHandlesBareValues()
    {
        Assert.Equal("On", EffectProbe.StripNodeValueDisplay("ToggleState = On(1)"));
        Assert.Equal("Expanded", EffectProbe.StripNodeValueDisplay("ExpandCollapseState = Expanded(0)"));
        // 本来就是裸值 → 原样返回
        Assert.Equal("42.5", EffectProbe.StripNodeValueDisplay("42.5"));
        // 值本身含 " = "（取首个 " = " 之后全部）不被破坏
        Assert.Equal("a = b", EffectProbe.StripNodeValueDisplay("Value = \"a = b\""));
        Assert.Null(EffectProbe.StripNodeValueDisplay(null));
    }
}
