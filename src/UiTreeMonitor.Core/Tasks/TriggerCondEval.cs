// 触发器条件运算符求值（20261225 触发变量重构；20261229 比较契约收口进本类）：
// · TryEvalTriggerOp：为真/为假/不包含/正则匹配——非本族返回 null 由调用方回落 Compare。
// · Compare：条件步骤与通用触发器（结构化条件+表达式版）共用的比较符求值，从 RecordingTaskRunner
//   原样收编（比较契约单源在此，表达式引擎 TriggerExpression 也调它）。
using System;
using UiTreeMonitor.Core.Models;

namespace UiTreeMonitor.Core.Tasks;

public static class TriggerCondEval
{
    /// <summary>TriggerOps 四运算符求值；非本族运算符返回 null（调用方回落 Compare）。
    /// 布尔解析失败（如 "abc"）=不满足（触发器轮询语义：条件不成立继续等，不判失败）。</summary>
    public static bool? TryEvalTriggerOp(string op, string left, string right) => op switch
    {
        TriggerOps.IsTrue => bool.TryParse(left, out var b) && b,
        TriggerOps.IsFalse => bool.TryParse(left, out var b) && !b,
        TriggerOps.NotContains => !left.Contains(right, StringComparison.Ordinal),
        TriggerOps.Regex => left != null && System.Text.RegularExpressions.Regex.IsMatch(left, right),
        _ => null,
    };

    /// <summary>条件比较符求值（条件步骤与通用触发器共用）：mode=Auto（默认，旧行为）——
    /// Contains 文本包含；Equal/NotEqual 双侧可解析数值按数值比否则文本比；
    /// > ≥ < ≤ fail-closed 要求双侧数值。显式类型优先：数值/文本/文本忽略大小写/布尔按类型比，
    /// 不满足类型前提即抛错（fail-closed，不静默回退）。</summary>
    public static bool Compare(string op, string left, string right, string mode = CompareModes.Auto)
    {
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        switch (mode)
        {
            case CompareModes.Number:
            {
                if (!double.TryParse(left, System.Globalization.NumberStyles.Float, inv, out var nl)
                    || !double.TryParse(right, System.Globalization.NumberStyles.Float, inv, out var nr))
                    throw new InvalidOperationException($"数值比较要求两侧都是数值（左='{left}' 右='{right}'）");
                return op switch
                {
                    ConditionOps.Contains => throw new InvalidOperationException("「包含」只适用于文本比较（当前比较类型=数值）"),
                    ConditionOps.Equal => nl == nr,
                    ConditionOps.NotEqual => nl != nr,
                    ConditionOps.GreaterOrEqual => nl >= nr,
                    ConditionOps.Less => nl < nr,
                    ConditionOps.LessOrEqual => nl <= nr,
                    _ => nl > nr,
                };
            }
            case CompareModes.Text:
            case CompareModes.TextIgnoreCase:
            {
                var ignore = mode == CompareModes.TextIgnoreCase;
                var cmpType = ignore ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                return op switch
                {
                    ConditionOps.Equal => string.Equals(left, right, cmpType),
                    ConditionOps.NotEqual => !string.Equals(left, right, cmpType),
                    ConditionOps.Contains => left.Contains(right, cmpType),
                    // 文本排序按当前比较口径（字典序；忽略大小写变体同口径）
                    ConditionOps.GreaterOrEqual => string.Compare(left, right, cmpType) >= 0,
                    ConditionOps.Less => string.Compare(left, right, cmpType) < 0,
                    ConditionOps.LessOrEqual => string.Compare(left, right, cmpType) <= 0,
                    _ => string.Compare(left, right, cmpType) > 0,
                };
            }
            case CompareModes.Bool:
            {
                if (!bool.TryParse(left, out var bl) || !bool.TryParse(right, out var br))
                    throw new InvalidOperationException($"布尔比较要求两侧都是 True/False（左='{left}' 右='{right}'）");
                var il = bl ? 1 : 0; var ir = br ? 1 : 0; // 排序口径：false < true
                return op switch
                {
                    ConditionOps.Equal => bl == br,
                    ConditionOps.NotEqual => bl != br,
                    ConditionOps.GreaterOrEqual => il >= ir,
                    ConditionOps.Less => il < ir,
                    ConditionOps.LessOrEqual => il <= ir,
                    ConditionOps.Greater => il > ir,
                    _ => throw new InvalidOperationException("「包含」只适用于文本比较（当前比较类型=布尔）"),
                };
            }
        }

        // Auto（默认）=旧行为：双侧可解析数值按数值比，否则文本比；> ≥ < ≤ 要求双侧数值
        switch (op)
        {
            case ConditionOps.Contains:
                return left.Contains(right, StringComparison.Ordinal);
            case ConditionOps.Equal:
            case ConditionOps.NotEqual:
            {
                double l = 0, r = 0; // 短路时另一侧不赋值——须预初始化（CS0165）
                var numeric = double.TryParse(left, System.Globalization.NumberStyles.Float, inv, out l)
                    && double.TryParse(right, System.Globalization.NumberStyles.Float, inv, out r);
                var eq = numeric ? l == r : string.Equals(left, right, StringComparison.Ordinal);
                return op == ConditionOps.Equal ? eq : !eq;
            }
            default:
            {
                if (!double.TryParse(left, System.Globalization.NumberStyles.Float, inv, out var gl)
                    || !double.TryParse(right, System.Globalization.NumberStyles.Float, inv, out var gr))
                    throw new InvalidOperationException($"条件 {op} 需要两侧都是数值（左='{left}' 右='{right}'）；如按文本比较请选比较类型=文本");
                return op switch
                {
                    ConditionOps.GreaterOrEqual => gl >= gr,
                    ConditionOps.Less => gl < gr,
                    ConditionOps.LessOrEqual => gl <= gr,
                    _ => gl > gr,
                };
            }
        }
    }
}
