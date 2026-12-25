// 触发器条件新运算符求值（20261225 触发变量重构）：为真/为假/不包含/正则匹配。
// 独立静态类=可脱离 Runner 单测；既有运算符返回 null 由调用方回落 CompareOperands（比较契约不在此复制）。
using System;
using UiTreeMonitor.Core.Models;

namespace UiTreeMonitor.Core.Tasks;

public static class TriggerCondEval
{
    /// <summary>TriggerOps 四运算符求值；非本族运算符返回 null（调用方回落 CompareOperands）。
    /// 布尔解析失败（如 "abc"）=不满足（触发器轮询语义：条件不成立继续等，不判失败）。</summary>
    public static bool? TryEvalTriggerOp(string op, string left, string right) => op switch
    {
        TriggerOps.IsTrue => bool.TryParse(left, out var b) && b,
        TriggerOps.IsFalse => bool.TryParse(left, out var b) && !b,
        TriggerOps.NotContains => !left.Contains(right, StringComparison.Ordinal),
        TriggerOps.Regex => left != null && System.Text.RegularExpressions.Regex.IsMatch(left, right),
        _ => null,
    };
}
