using System;
using System.Collections.Generic;
using UiTreeMonitor.Core.Uia;
using Xunit;

namespace UiTreeMonitor.Tests;

/// <summary>spec:v2 逐层身份（sig 编解码 / 三态判定）与 spec 解析的单测。</summary>
public class PathIdentityTests
{
    // ==== HashPart ====

    [Fact]
    public void HashPart_IsDeterministic_AndFixedLength()
    {
        var a = PathIdentity.HashPart("Button", 2);
        var b = PathIdentity.HashPart("Button", 2);
        Assert.Equal(a, b);
        Assert.Equal(2, a.Length);

        var long1 = PathIdentity.HashPart("保存", 3);
        Assert.Equal(3, long1.Length);
        // 字符集必须是 base36（保证 spec 串里不会出现分隔符冲突）
        foreach (var ch in long1)
            Assert.True(char.IsAsciiLetterOrDigit(ch), $"非 base36 字符: {ch}");
    }

    [Fact]
    public void HashPart_EmptyString_IsConstant()
    {
        // FNV-1a 空串 = 偏移基值（非零），恒定即可；空层在 EncodeLayer 已按 "-" 处理，不走哈希
        Assert.Equal(PathIdentity.HashPart("", 2), PathIdentity.HashPart("", 2));
        Assert.Equal(2, PathIdentity.HashPart("", 2).Length);
    }

    // ==== EncodeLayer ====

    [Fact]
    public void EncodeLayer_AllEmpty_IsDash()
    {
        Assert.Equal("-", PathIdentity.EncodeLayer(new LayerIdentity("", "", "")));
    }

    [Fact]
    public void EncodeLayer_TypeOnly_IsTwoChars()
    {
        var enc = PathIdentity.EncodeLayer(new LayerIdentity("Button", "", ""));
        Assert.Equal(2, enc.Length);
        Assert.DoesNotContain(".", enc);
    }

    [Fact]
    public void EncodeLayer_Full_IsThreeDotSeparatedParts()
    {
        var enc = PathIdentity.EncodeLayer(new LayerIdentity("Button", "btnSave", "保存"));
        var parts = enc.Split('.');
        Assert.Equal(3, parts.Length);
        Assert.Equal(2, parts[0].Length);
        Assert.Equal(3, parts[1].Length);
        Assert.Equal(3, parts[2].Length);
    }

    // ==== EncodeSig / DecodeSig ====

    [Fact]
    public void EncodeDecodeSig_RoundTrips()
    {
        var layers = new List<LayerIdentity>
        {
            new("Window", "MainWin", "主窗口"),
            new("Pane", "", ""),
            new("Button", "btnSave", "保存"),
        };
        var sig = PathIdentity.EncodeSig(layers);
        var decoded = PathIdentity.DecodeSig(sig);
        Assert.Equal(3, decoded.Length);
        // 逐层重编码一致（sig 是单向哈希，无法还原真值，只能验证编码结果逐层相等）
        for (var i = 0; i < layers.Count; i++)
            Assert.Equal(decoded[i], PathIdentity.EncodeLayer(layers[i]));
    }

    [Fact]
    public void EncodeSig_SameIdentity_SameEncoding_DifferentIdentity_DifferentEncoding()
    {
        var sig1 = PathIdentity.EncodeSig(new[] { new LayerIdentity("Button", "a", "x") });
        var sig2 = PathIdentity.EncodeSig(new[] { new LayerIdentity("Button", "a", "x") });
        var sig3 = PathIdentity.EncodeSig(new[] { new LayerIdentity("Button", "b", "x") });
        var sig4 = PathIdentity.EncodeSig(new[] { new LayerIdentity("Edit", "a", "x") });
        Assert.Equal(sig1, sig2);
        Assert.NotEqual(sig1, sig3);
        Assert.NotEqual(sig1, sig4);
    }

    // ==== Verify：三态 ====

    private static string[] SigOf(params LayerIdentity[] layers) =>
        PathIdentity.EncodeSig(layers).Split(',');

    [Fact]
    public void Verify_AllLayersMatch_ReturnsVerified()
    {
        var expected = SigOf(new LayerIdentity("Window", "", "主窗"), new LayerIdentity("Button", "b1", "确定"));
        var actual = new[] { new LayerIdentity("Window", "", "主窗"), new LayerIdentity("Button", "b1", "确定") };
        var v = PathIdentity.Verify(expected, actual);
        Assert.Equal(PathVerifyKind.Verified, v.Kind);
        Assert.Equal(2, v.VerifiedLayers);
        Assert.Equal(-1, v.DriftedAt);
    }

    [Fact]
    public void Verify_NameChanged_ReturnsWeak()
    {
        var expected = SigOf(new LayerIdentity("Window", "", "主窗"), new LayerIdentity("Button", "b1", "确定"));
        var actual = new[] { new LayerIdentity("Window", "", "主窗"), new LayerIdentity("Button", "b1", "确认") };
        var v = PathIdentity.Verify(expected, actual);
        Assert.Equal(PathVerifyKind.Weak, v.Kind);
        Assert.NotEmpty(v.Reasons);
    }

    [Fact]
    public void Verify_AutoIdChanged_ReturnsWeak()
    {
        var expected = SigOf(new LayerIdentity("Button", "b1", "确定"));
        var actual = new[] { new LayerIdentity("Button", "b2", "确定") };
        Assert.Equal(PathVerifyKind.Weak, PathIdentity.Verify(expected, actual).Kind);
    }

    [Fact]
    public void Verify_ControlTypeChanged_ReturnsDrifted_WithIndex()
    {
        var expected = SigOf(new LayerIdentity("Window", "", "主窗"), new LayerIdentity("Pane", "", ""), new LayerIdentity("Button", "b1", "确定"));
        var actual = new[] { new LayerIdentity("Window", "", "主窗"), new LayerIdentity("Edit", "", ""), new LayerIdentity("Button", "b1", "确定") };
        var v = PathIdentity.Verify(expected, actual);
        Assert.Equal(PathVerifyKind.Drifted, v.Kind);
        Assert.Equal(1, v.DriftedAt);
        Assert.Contains("ControlType", string.Join(";", v.Reasons));
    }

    [Fact]
    public void Verify_EmptyExpectedLayer_IsSkipped_AndCounted()
    {
        var expected = SigOf(new LayerIdentity("", "", ""), new LayerIdentity("Button", "b1", "确定"));
        var actual = new[] { new LayerIdentity("Pane", "", ""), new LayerIdentity("Button", "b1", "确定") };
        var v = PathIdentity.Verify(expected, actual);
        Assert.Equal(PathVerifyKind.Verified, v.Kind);
        Assert.Equal(1, v.SkippedLayers);
        Assert.Equal(1, v.VerifiedLayers);
    }

    [Fact]
    public void Verify_LayerCountMismatch_ReturnsWeak()
    {
        var expected = SigOf(new LayerIdentity("Window", "", "主窗"), new LayerIdentity("Pane", "", ""), new LayerIdentity("Button", "b1", "确定"));
        var actual = new[] { new LayerIdentity("Window", "", "主窗"), new LayerIdentity("Pane", "", "") };
        var v = PathIdentity.Verify(expected, actual);
        Assert.Equal(PathVerifyKind.Weak, v.Kind);
        Assert.Contains(v.Reasons, r => r.Contains("层数不符"));
    }

    // ==== IdentityPassed（全部层统一判据，2026-12-22 拍板：确定性唯一） ====

    [Fact]
    public void IdentityPassed_TypePlusNameCombo_Passes_IgnoringAutoIdDiff()
    {
        // 组合 A：ControlType+Name 全等即放行——autoId 变了不影响（组合判定，非三段全等）
        var exp = PathIdentity.EncodeLayer(new LayerIdentity("Window", "mainWin", "测试面板"));
        Assert.True(PathIdentity.IdentityPassed(exp, new LayerIdentity("Window", "win_v2", "测试面板")));
    }

    [Fact]
    public void IdentityPassed_AutoIdPlusNameCombo_Passes_IgnoringTypeDiff()
    {
        // 组合 B：AutomationId+Name 全等即放行——type 段不同不影响
        var exp = PathIdentity.EncodeLayer(new LayerIdentity("Window", "mainWin", "测试面板"));
        Assert.True(PathIdentity.IdentityPassed(exp, new LayerIdentity("Pane", "mainWin", "测试面板")));
    }

    [Fact]
    public void IdentityPassed_NameDiff_Fails_EvenIfTypeAndAutoIdMatch()
    {
        // Name 段两个组合都要求：名字变了 = 窗口不是那个窗口
        var exp = PathIdentity.EncodeLayer(new LayerIdentity("Window", "mainWin", "测试面板"));
        Assert.False(PathIdentity.IdentityPassed(exp, new LayerIdentity("Window", "mainWin", "别的窗")));
    }

    [Fact]
    public void IdentityPassed_BothCombosFail_Fails()
    {
        // type、autoId 都录了但都不符 → 两个组合都不成立 → 拒绝
        var exp = PathIdentity.EncodeLayer(new LayerIdentity("Window", "mainWin", "测试面板"));
        Assert.False(PathIdentity.IdentityPassed(exp, new LayerIdentity("Dialog", "otherWin", "测试面板")));
    }

    [Fact]
    public void IdentityPassed_DashLayer_Skips()
    {
        Assert.True(PathIdentity.IdentityPassed("-", new LayerIdentity("Window", "x", "任意")));
    }

    [Fact]
    public void IdentityPassed_ShortForms_Parsed()
    {
        // 期望串形态容错："xx"（仅 type）、"--.yyy.zzz"（type 缺）
        var typeOnly = PathIdentity.EncodeLayer(new LayerIdentity("Window", "", ""));
        Assert.True(PathIdentity.IdentityPassed(typeOnly, new LayerIdentity("Window", "a", "b")));

        var noType = $"--.{PathIdentity.HashPart("mainWin", 3)}.{PathIdentity.HashPart("测试面板", 3)}";
        Assert.True(PathIdentity.IdentityPassed(noType, new LayerIdentity("Window", "mainWin", "测试面板")));
        Assert.False(PathIdentity.IdentityPassed(noType, new LayerIdentity("Window", "mainWin", "别的")));
    }

    [Fact]
    public void IdentityPassed_OnlyNameRecorded_NameMatchPasses()
    {
        // type/autoId 都没录（录空=通配）：只剩 Name 段校验
        var exp = $"--.---.{PathIdentity.HashPart("测试面板", 3)}";
        Assert.True(PathIdentity.IdentityPassed(exp, new LayerIdentity("Window", "whatever", "测试面板")));
        Assert.False(PathIdentity.IdentityPassed(exp, new LayerIdentity("Window", "whatever", "别的")));
    }

    // ==== LayerHasAnchor（pixels sig[0] 录制端可用性门）====

    [Fact]
    public void LayerHasAnchor_RequiresNameOrAutoId()
    {
        // 有 Name/AutoId 锚 → 可录 pixels 窗口身份
        Assert.True(PathIdentity.LayerHasAnchor(PathIdentity.EncodeLayer(new LayerIdentity("Window", "", "主窗"))));
        Assert.True(PathIdentity.LayerHasAnchor(PathIdentity.EncodeLayer(new LayerIdentity("Window", "mainWin", ""))));
        // 仅 type（"xx"）或全空（"-"）→ 无锚：运行时会匹配所有同类顶层窗（必 ambiguous），录制端就拒
        Assert.False(PathIdentity.LayerHasAnchor(PathIdentity.EncodeLayer(new LayerIdentity("Window", "", ""))));
        Assert.False(PathIdentity.LayerHasAnchor("-"));
        Assert.False(PathIdentity.LayerHasAnchor(""));
    }

    // ==== SpecV2.Parse ====

    [Fact]
    public void Parse_V1Spec_ParsesLegacyFields()
    {
        var f = SpecV2.Parse("spec:v1|autoId=num5Button|name=%E4%BA%94|type=Button|class=Button|rect=10,20,30,40|rid=42.7.1");
        Assert.Equal("v1", f.Version);
        Assert.Equal("num5Button", f.AutomationId);
        Assert.Equal("五", f.Name); // URL 转义中文还原（%E4%BA%94 = U+4E94）
        Assert.Equal("Button", f.ControlType);
        Assert.True(f.HasRect);
        Assert.Equal(10, f.RectLeft);
        Assert.False(f.HasPathSig);
    }

    [Fact]
    public void Parse_V2Spec_ParsesWindowIdentityAndPathSig()
    {
        var spec = "spec:v2|proc=calc|pid=4321|title=%E8%AE%A1%E7%AE%97%E5%99%A8|path=0/2/11|sig=ab.cde,fgh.ijk,lm.nop" +
                   "|autoId=num5Button|name=%E4%BA%94|type=Button|class=Button|rect=10,20,30,40|rid=42.7.1";
        var f = SpecV2.Parse(spec);
        Assert.Equal("v2", f.Version);
        Assert.Equal("calc", f.Proc);
        Assert.Equal(4321u, f.Pid);
        Assert.Equal("计算器", f.Title);
        Assert.Equal(new[] { 0, 2, 11 }, f.Path);
        Assert.Equal(new[] { "ab.cde", "fgh.ijk", "lm.nop" }, f.Sig);
        Assert.Equal("num5Button", f.AutomationId);
        Assert.True(f.HasPathSig);
    }

    [Fact]
    public void Parse_CoordRecord_IsNotASpec()
    {
        Assert.Equal("", SpecV2.Parse("coord:v1|120,480").Version);
        Assert.Equal("", SpecV2.Parse("").Version);
    }

    [Fact]
    public void Parse_MalformedPath_LeavesPathNull()
    {
        var f = SpecV2.Parse("spec:v2|path=0/x/3|sig=a.b.c|autoId=ok");
        Assert.Null(f.Path);
        Assert.False(f.HasPathSig);
    }

    [Fact]
    public void Parse_PathSigLengthMismatch_HasPathSigFalse()
    {
        var f = SpecV2.Parse("spec:v2|path=0/1/2|sig=a.b|autoId=ok");
        Assert.False(f.HasPathSig);
    }

    [Fact]
    public void Parse_TitleContainingSeparator_SurvivesRoundTrip()
    {
        // 录制端 Esc 用 Uri.EscapeDataString：'|' 与 '=' 都会被转义，解析端必须还原
        var title = "a|b=c";
        var escaped = Uri.EscapeDataString(title);
        var f = SpecV2.Parse($"spec:v2|title={escaped}|autoId=x");
        Assert.Equal(title, f.Title);
    }

    // ==== WindowIdentityPassed（2026-12-29 拍板方案A：窗口层标题失配降级为线索放行+记账）====

    [Fact]
    public void WindowIdentityPassed_ExactMatch_PassesWithoutNote()
    {
        // Arrange：期望层直接由实际身份编码（全等）
        var actual = new LayerIdentity("Window", "", "梯形丝杆 - 搜索 - Microsoft Edge");
        var expected = PathIdentity.EncodeLayer(actual);

        // Act
        var (passed, note) = PathIdentity.WindowIdentityPassed(expected, actual);

        // Assert：全等放行且无记账（不掩盖任何漂移事实）
        Assert.True(passed);
        Assert.Null(note);
    }

    [Fact]
    public void WindowIdentityPassed_TitleChanged_PassesWithNote()
    {
        // Arrange：同类型窗口，录制后标题变了（20261229 实锤场景：浏览器打字/开标签页改标题）
        var expected = PathIdentity.EncodeLayer(new LayerIdentity("Window", "", "新建标签页 和另外 20 个页面 - Edge"));
        var actual = new LayerIdentity("Window", "", "123 - 搜索 和另外 21 个页面 - Edge");

        // Act
        var (passed, note) = PathIdentity.WindowIdentityPassed(expected, actual);

        // Assert：type 锚相符 → 放行，但必须带记账（放行不掩盖"标题已变"）
        Assert.True(passed);
        Assert.NotNull(note);
        Assert.Contains("标题", note);
    }

    [Fact]
    public void WindowIdentityPassed_TypeDrifted_Rejects()
    {
        // Arrange：窗口类型都变了（期望 Window，实际是别的类型）= 真漂移，方案A不豁免
        var expected = PathIdentity.EncodeLayer(new LayerIdentity("Window", "", "某个标题"));
        var actual = new LayerIdentity("Dialog", "", "别的标题");

        // Act
        var (passed, note) = PathIdentity.WindowIdentityPassed(expected, actual);

        // Assert：type 与 autoId 锚全不符 → 拒绝（调用方按 drifted fail-closed 处置）
        Assert.False(passed);
        Assert.Null(note);
    }

    [Fact]
    public void WindowIdentityPassed_AutoIdAnchorMatches_PassesWithNote()
    {
        // Arrange：type 变了但 autoId 锚相符（组合 B 的窗口层豁免形态）
        var expected = PathIdentity.EncodeLayer(new LayerIdentity("Window", "mainWin", "旧标题"));
        var actual = new LayerIdentity("Pane", "mainWin", "新标题");

        // Act
        var (passed, note) = PathIdentity.WindowIdentityPassed(expected, actual);

        // Assert
        Assert.True(passed);
        Assert.NotNull(note);
    }

    [Fact]
    public void WindowIdentityPassed_DashLayer_PassesWithoutNote()
    {
        // Arrange：整层录空（"-"）= 无法校验，跳过
        var actual = new LayerIdentity("Window", "", "任意标题");

        // Act
        var (passed, note) = PathIdentity.WindowIdentityPassed("-", actual);

        // Assert
        Assert.True(passed);
        Assert.Null(note);
    }

    [Fact]
    public void WindowIdentityPassed_TypeOnlyForm_TitleIrrelevant_PassesWithoutNote()
    {
        // Arrange：仅 type 形态（"xx"，sig 录端 name/aid 全空）——本就没有标题门，全等走 IdentityPassed
        var expected = PathIdentity.EncodeLayer(new LayerIdentity("Window", "", ""));
        var actual = new LayerIdentity("Window", "", "标题随便变");

        // Act
        var (passed, note) = PathIdentity.WindowIdentityPassed(expected, actual);

        // Assert
        Assert.True(passed);
        Assert.Null(note);
    }
}
