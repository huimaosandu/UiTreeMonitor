using System;
using System.Collections.Generic;
using UiTreeMonitor.Core.Uia;
using Xunit;

namespace UiTreeMonitor.Tests;

/// <summary>spec:v2 逐层身份（sig 编解码 / 三态判定）与 spec 解析、评分规则的单测。</summary>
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

    // ==== SpecResolver.Score（评分规则：Name 不符=候选而非命中）====

    private static Core.Uia.SpecQuery Q(string autoId = "", string name = "", string type = "", string cls = "") =>
        new() { AutomationId = autoId, Name = name, ControlType = type, ClassName = cls };

    [Fact]
    public void Score_FullMatch_Is90()
    {
        var s = SpecResolver.Score(Q("b1", "确定", "Button"), "b1", "确定", "Button", "", rectHit: false);
        Assert.Equal(90, s.Value);
        Assert.False(s.NameMismatch);
    }

    [Fact]
    public void Score_NameMismatch_IsFlagged_EvenWhenOtherwiseStrong()
    {
        // v1 的漏洞场景：autoId+type+rect 都对但 Name 变了 → 原来能凑过阈值直接命中
        var s = SpecResolver.Score(Q("b1", "确定", "Button"), "b1", "确认", "Button", "", rectHit: true);
        Assert.True(s.NameMismatch);
        Assert.Equal(75, s.Value); // 50+20+15-10
    }

    [Fact]
    public void Score_EmptyActualName_IsNeutral_NotMismatch()
    {
        var s = SpecResolver.Score(Q("", "确定", "Button"), "", "", "Button", "", rectHit: false);
        Assert.False(s.NameMismatch);
        Assert.Equal(20, s.Value);
    }

    [Fact]
    public void Score_RectOnly_IsBelowThreshold()
    {
        var s = SpecResolver.Score(Q(), "any", "any", "Any", "", rectHit: true);
        Assert.Equal(15, s.Value);
    }
}
