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
        if (string.IsNullOrWhiteSpace(expression))
            throw new InvalidOperationException("表达式为空");
        var p = new Parser(expression);
        var value = p.ParseExpr();
        p.SkipWs();
        if (p.AtEnd)
            return value;
        throw new InvalidOperationException($"表达式位置 {p.Pos} 有多余字符：'{expression}'");
    }

    /// <summary>先替换变量再求值（calc/condition 两侧共用）。</summary>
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

        // 加减（最低优先级）
        public double ParseExpr()
        {
            var left = ParseTerm();
            while (true)
            {
                SkipWs();
                if (AtEnd) return left;
                var c = _s[_i];
                if (c is not '+' and not '-') return left;
                _i++;
                var right = ParseTerm();
                left = c == '+' ? left + right : left - right;
            }
        }

        // 乘除模
        private double ParseTerm()
        {
            var left = ParseFactor();
            while (true)
            {
                SkipWs();
                if (AtEnd) return left;
                var c = _s[_i];
                if (c is not '*' and not '/' and not '%') return left;
                _i++;
                var right = ParseFactor();
                if ((c == '/' || c == '%') && right == 0)
                    throw new InvalidOperationException("表达式中出现除以 0");
                left = c switch { '*' => left * right, '/' => left / right, _ => left % right };
            }
        }

        // 一元负号 / 括号 / 数字
        private double ParseFactor()
        {
            SkipWs();
            if (AtEnd) throw new InvalidOperationException($"表达式在位置 {_i} 意外结束");
            if (_s[_i] == '-') { _i++; return -ParseFactor(); }
            if (_s[_i] == '+') { _i++; return ParseFactor(); }
            if (_s[_i] == '(')
            {
                _i++;
                var inner = ParseExpr();
                SkipWs();
                if (AtEnd || _s[_i] != ')')
                    throw new InvalidOperationException("表达式括号不配对");
                _i++;
                return inner;
            }
            var start = _i;
            while (_i < _s.Length && (char.IsDigit(_s[_i]) || _s[_i] == '.')) _i++;
            if (_i == start)
                throw new InvalidOperationException($"表达式位置 {_i} 不是数字/括号/负号：'{_s[_i]}'");
            if (!double.TryParse(_s[start.._i], NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
                throw new InvalidOperationException($"'{_s[start.._i]}' 不是合法数值");
            return value;
        }
    }
}
