// path+sig 逐层身份：spec:v2 的核心（参照 ui-automation-mcp PathIdentity 的短码思路，按本工具定位裁剪）
//
// ★ 为什么需要它：spec:v1 只存元素级属性快照（位置不是身份），回放端被迫模糊评分猜目标。
//   v2 在录制时刻把"从窗口根到目标元素的逐层身份 + 层序号"一并存下，回放时逐层比对——
//   漂移显式失败（drifted），弱相符如实记账（weak），全符才叫已验证（verified）。
//
// ★ sig 用哈希不存真值：spec 串不膨胀；哈希碰撞只会让判定"更宽松"（弱相符），不会误报漂移。
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace UiTreeMonitor.Core.Uia;

/// <summary>一层的身份三元组（ControlType 短名 / AutomationId / Name）。</summary>
public sealed record LayerIdentity(string Type, string AutoId, string Name);

/// <summary>逐层比对结论。</summary>
public enum PathVerifyKind
{
    /// <summary>所有非空层全部相符。</summary>
    Verified,
    /// <summary>有层弱相符（autoId 对但 Name 变 / autoId 换号但 Name 对 / 层数不符）——可用但如实记账。</summary>
    Weak,
    /// <summary>某层 ControlType 变了——目标已漂移，一个动作都不该发。</summary>
    Drifted,
}

/// <summary>Verify 的结果（含记账：验证了几层、跳过几层、错在哪）。</summary>
public sealed record PathVerdict
{
    public PathVerifyKind Kind { get; init; }
    public int VerifiedLayers { get; init; }
    public int SkippedLayers { get; init; }
    /// <summary>漂移发生的层号（0 基，仅 Kind=Drifted 时有意义）。</summary>
    public int DriftedAt { get; init; } = -1;
    /// <summary>弱相符/漂移的具体原因（日志与失败消息用）。</summary>
    public IReadOnlyList<string> Reasons { get; init; } = Array.Empty<string>();

    public static readonly PathVerdict Empty = new() { Kind = PathVerifyKind.Verified };
}

/// <summary>单层比对结论。</summary>
public enum LayerMatch
{
    /// <summary>期望层全空（"-"）：无法校验，跳过并记账。</summary>
    ExpectedEmpty,
    /// <summary>逐段全等。</summary>
    Same,
    /// <summary>type 段不同 → 漂移。</summary>
    TypeDiff,
    /// <summary>autoId/name 段不同（type 一致）→ 弱相符。</summary>
    AttrDiff,
}

/// <summary>sig 编解码与逐层判定（纯逻辑，无 UIA 依赖，可单测）。</summary>
public static class PathIdentity
{
    /// <summary>FNV-1a 32 位哈希 → base36 小写定长串（不足补 '0'）。空串返回全 '0'。</summary>
    public static string HashPart(string s, int chars)
    {
        var h = 2166136261u;
        foreach (var c in s ?? "")
        {
            h ^= c;
            h *= 16777619;
        }
        const string alphabet = "0123456789abcdefghijklmnopqrstuvwxyz";
        var sb = new StringBuilder(chars);
        for (var i = 0; i < chars; i++) { sb.Append('0'); }
        for (var i = chars - 1; i >= 0; i--)
        {
            sb[i] = alphabet[(int)(h % 36)];
            h /= 36;
        }
        return sb.ToString();
    }

    /// <summary>编码一层："xx.yyy.zzz"；type 空且另两项空 → "-"（整层无法校验）；仅 type 有 → "xx"。</summary>
    public static string EncodeLayer(LayerIdentity l)
    {
        var typePart = l.Type.Length > 0 ? HashPart(l.Type, 2) : "";
        var aidPart = l.AutoId.Length > 0 ? HashPart(l.AutoId, 3) : "";
        var namePart = l.Name.Length > 0 ? HashPart(l.Name, 3) : "";
        if (typePart.Length == 0 && aidPart.Length == 0 && namePart.Length == 0) return "-";
        if (aidPart.Length == 0 && namePart.Length == 0) return typePart;
        return $"{(typePart.Length == 0 ? "--" : typePart)}.{(aidPart.Length == 0 ? "---" : aidPart)}.{namePart}";
    }

    /// <summary>编码串是否带身份锚（Name 或 AutoId 段有值）：pixels sig[0] 录制端可用性门——
    /// 仅 type（"xx"）或全空（"-"）的窗运行时会匹配所有同类顶层窗（必 ambiguous 拒跑），
    /// pixels 窗口身份必须有锚，录制端就拒、不留到回放才失败。</summary>
    public static bool LayerHasAnchor(string encoded) => !string.IsNullOrEmpty(encoded) && encoded.Contains('.');

    /// <summary>编码整条 sig（层间 "," 连接——层内已用 "." 分段，层间不能用同字符）。</summary>
    public static string EncodeSig(IReadOnlyList<LayerIdentity> layers) =>
        string.Join(",", layers.Select(EncodeLayer));

    /// <summary>拆开一条 sig 为逐层串（不校验格式；格式坏按原样返回，让比对自然失配）。</summary>
    public static string[] DecodeSig(string sig) =>
        string.IsNullOrEmpty(sig) ? Array.Empty<string>() : sig.Split(',');

    /// <summary>逐层身份放行判据（2026-12-22 拍板：**全部层统一这一个规则，确定性唯一**）——
    /// sig = ControlType+AutomationId+Name；**任一组合 ControlType+Name 或 AutomationId+Name
    /// 全等即放行**（中间层/叶子层无差别，没有 weak 放行、没有重锚/重搜自愈：
    /// 不符即失败，宁可重录不猜目标）。段录空=通配；三段全空（"-"）整层跳过。
    /// ★ 唯一例外=窗口层（sig[0]）：2026-12-29 拍板方案A，走 WindowIdentityPassed——标题失配
    /// 降级为线索放行+记账（标题易变是 UI 文本本性，不是身份漂移）。
    /// 哈希段比较（sig 只存哈希）。期望串形态容错："xx"（仅 type）、"--.yyy.zzz"（type 缺）。</summary>
    public static bool IdentityPassed(string expectedLayer, LayerIdentity actual)
    {
        if (expectedLayer == "-") return true;
        var expSegs = expectedLayer.Split('.');
        var actEnc = EncodeLayer(actual);
        var actSegs = actEnc.Split('.');
        var expType = expSegs[0] == "--" ? "" : expSegs[0];
        var expAid = expSegs.Length > 1 && expSegs[1] != "---" ? expSegs[1] : "";
        var expName = expSegs.Length > 2 ? expSegs[2] : "";
        string Act(int i) => actSegs.Length > i ? actSegs[i] : "";

        // Name 段两个组合都要求：录了就必须相等（实际侧没名字 → 不等 → 拒绝）
        if (expName.Length > 0 && (Act(2).Length == 0 || Act(2) != expName)) return false;
        // 组合 A：ControlType+Name 全等；组合 B：AutomationId+Name 全等
        var comboType = expType.Length > 0 && Act(0) == expType;
        var comboAid = expAid.Length > 0 && Act(1) == expAid;
        return comboType || comboAid || (expType.Length == 0 && expAid.Length == 0);
    }

    /// <summary>窗口层（仅 sig[0]）放行判据（2026-12-29 拍板方案A：窗口标题是易变 UI 文本，
    /// 只当排序线索不做身份门——浏览器/编辑器的录制动作本身就会改标题（打字/开新标签页），
    /// 标题哈希当第 0 层致命判定则回放必死，20261229 日志三批实锤：录完 7 秒即漂）。
    /// 全等 → 放行无记账；仅 Name 段失配而 type/autoId 锚任一相符 → 放行并记账（Note 非 null）；
    /// type 与 autoId 锚全不符 → 拒绝（真漂移——窗口类型都变了，调用方按 drifted fail-closed 处置）。
    /// 元素层（≥1）不适用，仍走 IdentityPassed 全层严格。纯逻辑可单测。</summary>
    public static (bool Passed, string? Note) WindowIdentityPassed(string expectedLayer, LayerIdentity actual)
    {
        if (string.IsNullOrEmpty(expectedLayer) || expectedLayer == "-") return (true, null);
        if (IdentityPassed(expectedLayer, actual)) return (true, null); // 全等：无记账

        // 走到这 = 有段失配。窗口层只豁免 Name 段：type/autoId 锚任一相符即放行（与 IdentityPassed
        // 同款解析与哈希比较；期望串形态容错 "xx" / "--.yyy.zzz"）
        var expSegs = expectedLayer.Split('.');
        var expType = expSegs[0] == "--" ? "" : expSegs[0];
        var expAid = expSegs.Length > 1 && expSegs[1] != "---" ? expSegs[1] : "";
        var actEnc = EncodeLayer(actual).Split('.');
        string Act(int i) => actEnc.Length > i ? actEnc[i] : "";
        var typeOk = expType.Length > 0 && Act(0) == expType;
        var aidOk = expAid.Length > 0 && Act(1) == expAid;
        if (typeOk || aidOk)
            return (true, $"窗口标题已变（期望 name 哈希={(expSegs.Length > 2 ? expSegs[2] : "无")}，实际 name='{actual.Name}'）——标题按方案A降级为线索，放行并记账");
        return (false, null);
    }

    /// <summary>单层比对：期望串 vs 实际身份（实际侧现场编码后逐段比）。</summary>
    public static LayerMatch CompareLayer(string expectedLayer, LayerIdentity actual)
    {
        if (expectedLayer == "-") return LayerMatch.ExpectedEmpty;
        var actualEnc = EncodeLayer(actual);
        if (actualEnc == expectedLayer) return LayerMatch.Same;

        // type 段：前 2 位（实际可能只有 "xx" 形态——无 aid/name 时）
        var expType = expectedLayer.Length >= 2 ? expectedLayer[..2] : expectedLayer;
        var actType = actualEnc.Length >= 2 ? actualEnc[..2] : actualEnc;
        if (expType != actType) return LayerMatch.TypeDiff;
        return LayerMatch.AttrDiff;
    }

    /// <summary>逐层判定：期望 sig 逐层串 vs 实际身份链（三态语义参考实现 + 单测底座；
    /// 生产定位已统一走 IdentityPassed——2026-12-22 拍板后无 weak 放行，此函数仅保留给
    /// 既有单测与差异解释，不再参与回放定位）。</summary>
    public static PathVerdict Verify(IReadOnlyList<string> expectedLayers, IReadOnlyList<LayerIdentity> actualLayers)
    {
        var reasons = new List<string>();
        var verified = 0;
        var skipped = 0;
        var weak = false;

        var n = Math.Min(expectedLayers.Count, actualLayers.Count);
        for (var i = 0; i < n; i++)
        {
            switch (CompareLayer(expectedLayers[i], actualLayers[i]))
            {
                case LayerMatch.ExpectedEmpty:
                    skipped++;
                    break;
                case LayerMatch.Same:
                    verified++;
                    break;
                case LayerMatch.TypeDiff:
                    return new PathVerdict
                    {
                        Kind = PathVerifyKind.Drifted,
                        VerifiedLayers = verified,
                        SkippedLayers = skipped,
                        DriftedAt = i,
                        Reasons = new[] { $"第 {i} 层 ControlType 不符（期望 sig={expectedLayers[i]}，实际 type={actualLayers[i].Type}）" },
                    };
                case LayerMatch.AttrDiff:
                    weak = true;
                    verified++;
                    reasons.Add($"第 {i} 层身份弱相符（sig 期望={expectedLayers[i]}，实际 autoId='{actualLayers[i].AutoId}' name='{actualLayers[i].Name}'）");
                    break;
            }
        }

        if (expectedLayers.Count != actualLayers.Count)
        {
            weak = true;
            reasons.Add($"层数不符（期望 {expectedLayers.Count} 层，实际 {actualLayers.Count} 层，已验证前缀 {verified} 层）");
        }

        return new PathVerdict
        {
            Kind = weak ? PathVerifyKind.Weak : PathVerifyKind.Verified,
            VerifiedLayers = verified,
            SkippedLayers = skipped,
            Reasons = reasons,
        };
    }
}

/// <summary>spec 串的解析结果（v1/v2/v3 通用；非 spec 串 Version 为空串）。</summary>
public sealed record SpecFields
{
    public string Version { get; init; } = "";          // "v1" / "v2" / "v3" / ""（非 spec）
    /// <summary>v3：路线声明（Routes.Structure/Pixels）。缺 route 为空串——回放端据此显式拒绝，不猜默认值。</summary>
    public string Route { get; init; } = "";
    public string AutomationId { get; init; } = "";
    public string Name { get; init; } = "";
    public string ControlType { get; init; } = "";
    public string ClassName { get; init; } = "";
    public string RuntimeId { get; init; } = "";
    public string Proc { get; init; } = "";             // v2：进程名（模糊匹配，不硬校验）
    public uint Pid { get; init; }                      // v2：录制时进程 id（可作窗口枚举线索，重启后失效）
    public string Title { get; init; } = "";            // v2：顶层窗口标题
    public int[]? Path { get; init; }                   // v2：窗口根 → 目标的层序号
    public string[]? Sig { get; init; }                 // v2：逐层 sig（与 Path 等长）
    public bool HasRect { get; init; }
    public int RectLeft { get; init; }
    public int RectTop { get; init; }
    public int RectRight { get; init; }
    public int RectBottom { get; init; }
    // v3 pixels 路线三件套（拍板定稿：标题复用 Title 字段；无 proc、无整窗哈希）
    public bool HasWinRect { get; init; }               // pixels：录制时窗口矩形 l,t,w,h
    public int WinLeft { get; init; }
    public int WinTop { get; init; }
    public int WinWidth { get; init; }
    public int WinHeight { get; init; }
    public bool HasAt { get; init; }                    // pixels：动作点（窗口相对像素偏移）
    public int AtX { get; init; }
    public int AtY { get; init; }

    public bool HasPathSig => Path is { Length: > 0 } && Sig is { Length: > 0 } && Path.Length == Sig.Length;
}

/// <summary>spec 串解析（"spec:v1|k=v|…" / "spec:v2|proc=|pid=|title=|path=|sig=|k=v|…"；纯逻辑可单测）。</summary>
public static class SpecV2
{
    public static SpecFields Parse(string spec)
    {
        var f = new SpecFields();
        if (string.IsNullOrEmpty(spec)) return f;

        var segs = spec.Split('|');
        if (segs[0] == "spec:v1") f = f with { Version = "v1" };
        else if (segs[0] == "spec:v2") f = f with { Version = "v2" };
        else if (segs[0] == "spec:v3") f = f with { Version = "v3" };
        else return f; // coord:v1 / 其他 → 非 spec

        foreach (var seg in segs.Skip(1))
        {
            var eq = seg.IndexOf('=');
            if (eq <= 0) continue;
            var k = seg[..eq];
            string v;
            try { v = Uri.UnescapeDataString(seg[(eq + 1)..]); }
            catch { v = seg[(eq + 1)..]; } // 转义坏的旧串按原值用，不炸解析
            switch (k)
            {
                case "autoId": f = f with { AutomationId = v }; break;
                case "name": f = f with { Name = v }; break;
                case "type": f = f with { ControlType = v }; break;
                case "class": f = f with { ClassName = v }; break;
                case "rid": f = f with { RuntimeId = v }; break;
                case "proc": f = f with { Proc = v }; break;
                case "title": f = f with { Title = v }; break;
                case "pid": f = uint.TryParse(v, out var pid) ? f with { Pid = pid } : f; break;
                case "path":
                    var parts = v.Split('/', StringSplitOptions.RemoveEmptyEntries);
                    var path = new int[parts.Length];
                    var ok = true;
                    for (var i = 0; i < parts.Length; i++)
                    {
                        if (!int.TryParse(parts[i], out path[i]) || path[i] < 0) { ok = false; break; }
                    }
                    f = ok ? f with { Path = path } : f;
                    break;
                case "sig": f = f with { Sig = PathIdentity.DecodeSig(v) }; break;
                case "route": f = f with { Route = v }; break; // v3：路线声明；回放端对空/未知值显式拒绝
                case "winrect": // v3 pixels：录制时窗口矩形 l,t,w,h
                    var w = v.Split(',');
                    if (w.Length == 4 && int.TryParse(w[0], out var wl) && int.TryParse(w[1], out var wt)
                        && int.TryParse(w[2], out var ww) && int.TryParse(w[3], out var wh))
                        f = f with { HasWinRect = true, WinLeft = wl, WinTop = wt, WinWidth = ww, WinHeight = wh };
                    break;
                case "at": // v3 pixels：动作点（窗口相对像素偏移）
                    var a = v.Split(',');
                    if (a.Length == 2 && int.TryParse(a[0], out var ax) && int.TryParse(a[1], out var ay))
                        f = f with { HasAt = true, AtX = ax, AtY = ay };
                    break;
                case "rect":
                    var r = v.Split(',');
                    if (r.Length == 4 && int.TryParse(r[0], out var rl) && int.TryParse(r[1], out var rt)
                        && int.TryParse(r[2], out var rr) && int.TryParse(r[3], out var rb))
                        f = f with { HasRect = true, RectLeft = rl, RectTop = rt, RectRight = rr, RectBottom = rb };
                    break;
            }
        }
        return f;
    }
}
