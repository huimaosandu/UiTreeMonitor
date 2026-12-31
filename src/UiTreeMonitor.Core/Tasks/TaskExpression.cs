// 任务表达式引擎：{变量} 替换 + 安全算术求值（递归下降，不做代码生成、无外部求值面）
// 供 calc/condition 步骤与动作参数传参共用；未知变量一律抛错（fail-closed，不做静默空串回退）
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;

namespace UiTreeMonitor.Core.Tasks;

/// <summary>任务变量引用与算术表达式求值。</summary>
public static class TaskExpression
{
    /// <summary>变量引用形如 {name}，名字 = 字母/下划线开头，后接字母/数字/下划线。
    /// 另支持监控多值子引用 {name.2}..{name.N}（点号后只能跟数字——监控步第 2..N 条提取规则
    /// 的产出变量，见 RecordingTaskRunner.ExecuteMonitorStep；点号名不由用户声明，IsValidVarName 不放行）。</summary>
    public static readonly Regex VarPattern = new(@"\{([A-Za-z_][A-Za-z0-9_]*(?:\.[0-9]+)?)\}", RegexOptions.Compiled);

    private static readonly Regex VarNamePattern = new(@"^[A-Za-z_][A-Za-z0-9_]*$", RegexOptions.Compiled);

    /// <summary>步骤寻址引用 {N.字段}（项10，2026-12-23 批3；20261225 同族扩展；20261228 字段英文化，不留旧名别名）：
    /// N=步骤树序号（IndexText 同款编号 1、1.1），字段 ∈ Result/Ok/StartTime/EndTime。
    /// 替换不在本类做——运行期由 RecordingTaskRunner 把已执行步骤的记账并入替换表（未执行/不存在序号
    /// 在 Runner 侧 fail-closed 报错，错误文案要指出"哪一步没执行"，通用变量报错说不清）。</summary>
    public static readonly Regex StepResultPattern = new(
        @"\{(@?[0-9]+(?:\.[0-9]+)*)\.(Result|Ok|StartTime|EndTime)\}", RegexOptions.Compiled);

    /// <summary>聚合步骤变量 {ok}/{startTime}/{endTime}（20261228 用户定口径："默认不特意选步骤"的引用目标）：
    /// ok=前面已执行步骤全部成功才 True（截图步骤以保存完成为准）、startTime=第一步骤开始、endTime=最近完成步骤结束。
    /// 保留名替换不在本类做——取数源（已执行步骤记账 + 截图落盘确认）在 RecordingTaskRunner；求值前于普通 {变量}
    /// 之前拦截（否则 {ok} 会先被通用替换当未定义变量抛错）。用户自建变量占用这三个名字会被保留名遮蔽。</summary>
    public static readonly Regex AggregateVarPattern = new(
        @"\{(ok|startTime|endTime)\}", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>变量名是否合法（编辑器校验用）。</summary>
    public static bool IsValidVarName(string name) => VarNamePattern.IsMatch(name ?? "");

    /// <summary>把文本里的 {变量} 全部替换为变量值；未定义变量抛错（fail-closed）。
    /// 例："阈值 {limit} 的 2 倍" / "{a} * {b} + 1"。</summary>
    public static string Substitute(string text, IReadOnlyDictionary<string, string> vars)
    {
        if (string.IsNullOrEmpty(text)) return text ?? "";
        return VarPattern.Replace(text, m =>
        {
            var name = m.Groups[1].Value;
            if (!vars.TryGetValue(name, out var value))
                throw new InvalidOperationException($"变量 {{{name}}} 不存在（先插入读值/计算步骤生成它）");
            return value ?? "";
        });
    }

    /// <summary>算术表达式求值：+ - * / % 与括号、一元负号，十进制小数（Invariant 区域设置）。
    /// 除以 0 抛错。例："({a} + 2) * 3.5"。</summary>
    public static double Eval(string expression)
    {
        var v = EvalAny(expression);
        return v switch
        {
            double d => d,
            bool => throw new InvalidOperationException("表达式结果是布尔值，不能作为数值使用（结果类型由表达式决定：true/false→布尔，&→文本）"),
            _ => throw new InvalidOperationException($"表达式结果是文本 '{v}'，不能作为数值使用（文本拼接结果请直接存变量，勿再参与算术）"),
        };
    }

    /// <summary>表达式求值（项6 批3，类型化版）：返回 double（纯算术）/ string（含 &amp; 拼接或文本字面量）/ bool（true·false 字面量）。
    /// · 运算符：+ - * / %（仅数值，遇到文本 fail-closed 报错）与 &amp;（文本拼接，最低优先级，任意类型转文本相连）。
    /// · 函数：abs(x)、round(x[,小数位])（数值），len(x)（任意值的字符数）。
    /// · 字面量：数字、'单引号'/"双引号" 字符串、true/false（不区分大小写）、裸标识词（如 len(成功)）。
    /// 例："({a} + 2) * 3.5"、"''{名字}' 的得分：' &amp; {分数}"、"len('{lastResult}') &gt; 0"。</summary>
    public static object EvalAny(string expression)
    {
        if (string.IsNullOrWhiteSpace(expression))
            throw new InvalidOperationException("表达式为空");
        var p = new Parser(expression);
        var value = p.ParseConcat();
        p.SkipWs();
        if (p.AtEnd)
            return value;
        throw new InvalidOperationException($"表达式位置 {p.Pos} 有多余字符：'{expression}'");
    }

    /// <summary>任意值 → 展示文本（&amp; 拼接与 len 的统一口径）：数值 "0.######" Invariant、布尔 True/False、文本原样。</summary>
    public static string TextOf(object value) => value switch
    {
        double d => d.ToString("0.######", CultureInfo.InvariantCulture),
        bool b => b ? "True" : "False",
        string s => s,
        _ => value?.ToString() ?? "",
    };

    /// <summary>先替换变量再求值（条件操作数共用，返回数值）。</summary>
    public static double SubstituteAndEval(string expression, IReadOnlyDictionary<string, string> vars)
        => Eval(Substitute(expression, vars));

    private sealed class Parser
    {
        private readonly string _s;
        private int _i;

        public Parser(string s) => _s = s;
        public int Pos => _i;
        public bool AtEnd => _i >= _s.Length;

        public void SkipWs() { while (_i < _s.Length && char.IsWhiteSpace(_s[_i])) _i++; }

        // 拼接（最低优先级）：& 把两侧按文本口径相连，结果类型=文本
        public object ParseConcat()
        {
            var left = ParseExpr();
            while (true)
            {
                SkipWs();
                if (AtEnd || _s[_i] != '&') return left;
                _i++;
                var right = ParseExpr();
                left = TextOf(left) + TextOf(right);
            }
        }

        // 加减（数值；遇文本/布尔 fail-closed 报错）。AsNum 惰性：只在真的出现运算符时才要求数值——
        // 纯文本/布尔表达式（'ab'、true）原样通过（批3 修正：急切 AsNum 会误拒无运算符的类型化结果）
        public object ParseExpr()
        {
            var left = ParseTerm();
            while (true)
            {
                SkipWs();
                if (AtEnd) return left;
                var c = _s[_i];
                if (c is not '+' and not '-') return left;
                _i++;
                var right = AsNum(ParseTerm(), "加减");
                left = c == '+' ? AsNum(left, "加减") + right : AsNum(left, "加减") - right;
            }
        }

        // 乘除模（数值）——同上惰性 AsNum
        private object ParseTerm()
        {
            var left = ParseFactor();
            while (true)
            {
                SkipWs();
                if (AtEnd) return left;
                var c = _s[_i];
                if (c is not '*' and not '/' and not '%') return left;
                _i++;
                var l = AsNum(left, "乘除模");
                var r = AsNum(ParseFactor(), "乘除模");
                if ((c == '/' || c == '%') && r == 0)
                    throw new InvalidOperationException("表达式中出现除以 0");
                left = c switch { '*' => l * r, '/' => l / r, _ => l % r };
            }
        }

        /// <summary>运算数取数值：double 放行；字符串可解析数值则解析（变量替换产出的 "3"），否则报错指明运算种类。</summary>
        private static double AsNum(object v, string opKind)
        {
            if (v is double d) return d;
            if (v is string s && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var n))
                return n;
            throw new InvalidOperationException(
                v is bool ? $"布尔值不能参与{opKind}运算（比较布尔请用条件步骤的布尔类型）"
                : $"{opKind}运算遇到非数值文本 '{v}'（文本拼接请用 &）");
        }

        // 函数调用 / 一元负号 / 括号 / 字面量
        private object ParseFactor()
        {
            SkipWs();
            if (AtEnd) throw new InvalidOperationException($"表达式在位置 {_i} 意外结束");
            var c = _s[_i];
            if (c == '-') { _i++; return -AsNum(ParseFactor(), "负号"); }
            if (c == '+') { _i++; return AsNum(ParseFactor(), "正号"); }
            if (c == '(')
            {
                _i++;
                var inner = ParseConcat();
                SkipWs();
                if (AtEnd || _s[_i] != ')')
                    throw new InvalidOperationException("表达式括号不配对");
                _i++;
                return inner;
            }
            if (c is '\'' or '"') // 引号字符串字面量：'任意文本'（无转义，到配对引号为止）
            {
                _i++;
                var end = _s.IndexOf(c, _i);
                if (end < 0) throw new InvalidOperationException($"位置 {_i} 的引号字符串没有配对结束引号");
                var text = _s[_i..end];
                _i = end + 1;
                return text;
            }
            if (char.IsDigit(c) || c == '.')
            {
                var start = _i;
                while (_i < _s.Length && (char.IsDigit(_s[_i]) || _s[_i] == '.')) _i++;
                if (!double.TryParse(_s[start.._i], NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
                    throw new InvalidOperationException($"'{_s[start.._i]}' 不是合法数值");
                return value;
            }
            if (char.IsLetter(c) || c == '_') // 函数 / true·false / 裸标识词（按文本）
            {
                var start = _i;
                while (_i < _s.Length && (char.IsLetterOrDigit(_s[_i]) || _s[_i] == '_')) _i++;
                var word = _s[start.._i];
                SkipWs();
                if (_i < _s.Length && _s[_i] == '(')
                {
                    _i++;
                    var arg = ParseConcat();
                    SkipWs();
                    double? optArg = null;
                    if (!AtEnd && _s[_i] == ',') // round(x, 小数位)
                    {
                        _i++;
                        optArg = AsNum(ParseConcat(), "函数参数");
                        SkipWs();
                    }
                    if (AtEnd || _s[_i] != ')')
                        throw new InvalidOperationException("函数调用的括号不配对");
                    _i++;
                    return word switch
                    {
                        "abs" => Math.Abs(AsNum(arg, "abs()")),
                        "round" => Math.Round(AsNum(arg, "round()"), (int?)optArg ?? 0, MidpointRounding.AwayFromZero),
                        "len" => (double)TextOf(arg).Length,
                        _ => throw new InvalidOperationException($"未知函数 '{word}'（仅支持 abs/round/len）"),
                    };
                }
                if (word.Equals("true", StringComparison.OrdinalIgnoreCase)) return true;
                if (word.Equals("false", StringComparison.OrdinalIgnoreCase)) return false;
                return word; // 裸标识词按文本（len(成功)=2）
            }
            throw new InvalidOperationException($"表达式位置 {_i} 不是数字/括号/引号/负号：'{c}'");
        }
    }
}
