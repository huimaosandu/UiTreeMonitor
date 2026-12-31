// 触发器条件表达式引擎（20261229 用户重设计："触发条件=多行输入 + 插入变量与计算符号"）：
// · 操作数：{变量}/{N.字段}/{ok} 等花括号引用（取数委托调用方=Runner 的统一替换入口）、数字、'单引号字符串'、裸词字符串。
// · 算术（20261229 计算符号指令）：+ - * / % 与一元负号——操作数须数值（fail-closed），优先级 比较 > 加减 > 乘除 > 一元。
// · 比较（符号优先，用户明示"使用符号不要使用文字"）：== != > >= < <= ；包含 / 不包含 / 正则匹配
//   是无通用符号的保留短词（可输入）。比较口径单源=TriggerCondEval.Compare（Auto：双侧数值按数值比，否则文本比）。
// · 逻辑：&&（且，∩ 同义）、||（或，∪ 同义）、!（非）、( ) 括号——用户原话「(A∩B)或C」即 (A) && (B) || C；
//   用户确认"独立条件用()涵括"是编辑建议而非语法必需（括号同时服务布尔分组与算术分组）。
// · 裸布尔操作数=为真（{3.Ok} 单写即成立；非布尔值按不成立继续轮询——TriggerOps.IsTrue 同语义，不判失败）。
// · 解析 fail-closed：语法错误带位置（DryRun 供保存校验）；运行期引用取数/算术类型错误由求值上抛（Runner 包装=任务失败）。
using System;
using System.Collections.Generic;

namespace UiTreeMonitor.Core.Tasks;

public static class TriggerExpression
{
    // ==== 词法 ====

    private enum K { Var, Str, Num, Word, Op, LParen, RParen, End }

    private readonly record struct Tok(K Kind, string Text, int Pos);

    /// <summary>保留词运算符（无通用符号的比较符；存储值与 ConditionOps/TriggerOps 同键）。</summary>
    private static readonly string[] WordOps = { "包含", "不包含", "正则匹配", "正则" };

    private static List<Tok> Tokenize(string s)
    {
        var toks = new List<Tok>();
        var i = 0;
        while (i < s.Length)
        {
            var c = s[i];
            if (char.IsWhiteSpace(c)) { i++; continue; }
            if (c == '{')
            {
                var close = s.IndexOf('}', i);
                if (close < 0)
                    throw new FormatException($"位置 {i + 1}：花括号引用缺少闭合 '}}'");
                toks.Add(new Tok(K.Var, s.Substring(i, close - i + 1), i));
                i = close + 1;
                continue;
            }
            if (c == '\'')
            {
                var close = s.IndexOf('\'', i + 1);
                if (close < 0)
                    throw new FormatException($"位置 {i + 1}：字符串字面量缺少闭合单引号");
                toks.Add(new Tok(K.Str, s[(i + 1)..close], i));
                i = close + 1;
                continue;
            }
            if (char.IsDigit(c) || (c == '.' && i + 1 < s.Length && char.IsDigit(s[i + 1])))
            {
                var j = i;
                while (j < s.Length && (char.IsDigit(s[j]) || s[j] == '.')) j++;
                toks.Add(new Tok(K.Num, s[i..j], i));
                i = j;
                continue;
            }
            if (c == '(') { toks.Add(new Tok(K.LParen, "(", i)); i++; continue; }
            if (c == ')') { toks.Add(new Tok(K.RParen, ")", i)); i++; continue; }
            foreach (var (sym, key) in new[] { ("==", "="), ("!=", "≠"), (">=", "≥"), ("<=", "≤"), ("&&", "&&"), ("||", "||") })
            {
                if (i + sym.Length <= s.Length && string.CompareOrdinal(s, i, sym, 0, sym.Length) == 0)
                {
                    toks.Add(new Tok(K.Op, key, i)); // 归一成引擎比较键（ConditionOps/TriggerLogic 同值）
                    i += sym.Length;
                    goto next;
                }
            }
            if ("=!><∩∪+-*/%".IndexOf(c) >= 0)
            {
                toks.Add(new Tok(K.Op, c switch
                {
                    '=' => "=", '>' => ">", '<' => "<", '∩' => "&&", '∪' => "||",
                    '+' => "+", '-' => "-", '*' => "*", '/' => "/", '%' => "%",
                    _ => "!",
                }, i));
                i++;
                continue;
            }
            if (char.IsLetter(c) || c == '_')
            {
                var j = i;
                while (j < s.Length && (char.IsLetterOrDigit(s[j]) || s[j] == '_')) j++;
                var word = s[i..j];
                toks.Add(Array.IndexOf(WordOps, word) >= 0
                    ? new Tok(K.Op, word == "正则" ? "正则匹配" : word, i) // 短写归一
                    : new Tok(K.Word, word, i));
                i = j;
                continue;
            }
            throw new FormatException($"位置 {i + 1}：无法识别的字符 '{c}'（可用：== != > >= < <= && || ! ∩ ∪ + - * / % ( ) 包含 不包含 正则匹配）");
        next: ;
        }
        toks.Add(new Tok(K.End, "", s.Length));
        return toks;
    }

    // ==== 语法（递归下降；优先级 ! > 比较 > 加减 > 乘除/一元负号 > 操作数）====

    private abstract class Node;

    /// <summary>逻辑组合：Op ∈ && || !（R=null 表一元非）。</summary>
    private sealed class LogicNode(string op, Node l, Node? r) : Node
    {
        public string Op { get; } = op;
        public Node L { get; } = l;
        public Node? R { get; } = r;
    }

    /// <summary>比较：Op ∈ == != > >= < <= 包含 不包含 正则匹配（两侧=算术层节点）。</summary>
    private sealed class CmpNode(string op, Node l, Node r) : Node
    {
        public string Op { get; } = op;
        public Node L { get; } = l;
        public Node R { get; } = r;
    }

    /// <summary>算术：Op ∈ + - * / % neg（neg=一元负号，R=null）（20261229 计算符号指令）。</summary>
    private sealed class ArithNode(string op, Node l, Node? r) : Node
    {
        public string Op { get; } = op;
        public Node L { get; } = l;
        public Node? R { get; } = r;
    }

    private sealed class OperandNode(K kind, string text, int pos) : Node
    {
        public K Kind { get; } = kind;
        public string Text { get; } = text;
        public int Pos { get; } = pos;
    }

    private static Node ParseOr(List<Tok> toks, ref int p)
    {
        var left = ParseAnd(toks, ref p);
        while (toks[p].Kind == K.Op && toks[p].Text == "||")
        {
            p++;
            left = new LogicNode("||", left, ParseAnd(toks, ref p));
        }
        return left;
    }

    private static Node ParseAnd(List<Tok> toks, ref int p)
    {
        var left = ParseUnary(toks, ref p);
        while (toks[p].Kind == K.Op && toks[p].Text == "&&")
        {
            p++;
            left = new LogicNode("&&", left, ParseUnary(toks, ref p));
        }
        return left;
    }

    private static Node ParseUnary(List<Tok> toks, ref int p)
    {
        if (toks[p].Kind == K.Op && toks[p].Text == "!")
        {
            p++;
            return new LogicNode("!", ParseUnary(toks, ref p), null);
        }
        return ParseCompare(toks, ref p);
    }

    /// <summary>比较层：算术值的单目比较（== != > >= < <= 包含 不包含 正则匹配）；无比较符=裸值（按"为真"口径）。</summary>
    private static Node ParseCompare(List<Tok> toks, ref int p)
    {
        var left = ParseAdd(toks, ref p);
        var t = toks[p];
        if (t.Kind != K.Op || t.Text is "&&" or "||" or "!" or "+" or "-" or "*" or "/" or "%") return left;
        p++;
        if (toks[p].Kind == K.End)
            throw new FormatException($"位置 {toks[p].Pos + 1}：比较符「{t.Text}」缺少右操作数");
        return new CmpNode(t.Text, left, ParseAdd(toks, ref p));
    }

    /// <summary>算术加减层：± 同级左结合，优先级低于比较（{a}+1 > 3 成立）。</summary>
    private static Node ParseAdd(List<Tok> toks, ref int p)
    {
        var left = ParseMul(toks, ref p);
        while (toks[p].Kind == K.Op && toks[p].Text is "+" or "-")
        {
            var op = toks[p].Text;
            p++;
            left = new ArithNode(op, left, ParseMul(toks, ref p));
        }
        return left;
    }

    /// <summary>算术乘除层：* / % 同级左结合，优先级高于加减（2+3*4=14）。</summary>
    private static Node ParseMul(List<Tok> toks, ref int p)
    {
        var left = ParsePrimary(toks, ref p);
        while (toks[p].Kind == K.Op && toks[p].Text is "*" or "/" or "%")
        {
            var op = toks[p].Text;
            p++;
            left = new ArithNode(op, left, ParsePrimary(toks, ref p));
        }
        return left;
    }

    private static Node ParsePrimary(List<Tok> toks, ref int p)
    {
        // 一元正负号：-5、-{a}、-(2+3)（+ 一元恒等直接穿透）
        if (toks[p].Kind == K.Op && toks[p].Text is "-" or "+")
        {
            var sign = toks[p].Text;
            p++;
            var inner = ParsePrimary(toks, ref p);
            return sign == "-" ? new ArithNode("neg", inner, null) : inner;
        }
        var t = toks[p];
        switch (t.Kind)
        {
            case K.LParen:
            {
                p++;
                var inner = ParseOr(toks, ref p);
                if (toks[p].Kind != K.RParen)
                    throw new FormatException($"位置 {toks[p].Pos + 1}：括号不匹配——缺 ')'（位置 {t.Pos + 1} 的 '(' 没闭合）");
                p++;
                return inner;
            }
            case K.Var or K.Str or K.Num or K.Word:
                p++;
                return new OperandNode(t.Kind, t.Text, t.Pos);
            default:
                throw new FormatException(
                    t.Kind == K.End
                        ? $"位置 {t.Pos + 1}：表达式意外结束（缺操作数或右括号）"
                        : $"位置 {t.Pos + 1}：这里不能是「{t.Text}」（应为变量/字面量或 '('）");
        }
    }

    // ==== 求值 ====

    /// <summary>求值：resolve=花括号引用取数（整段 "{...}" 传入，含统一替换/步骤寻址/聚合口径）；
    /// compare=比较符求值（TriggerCondEval.Compare，Auto 口径）。解析失败抛 FormatException（带位置），
    /// 引用取数/类型不符错误由委托原样上抛（fail-closed）。</summary>
    public static bool Evaluate(string expression, Func<string, string> resolve,
        Func<string, string, string, bool> compare)
    {
        var toks = Tokenize(expression);
        var p = 0;
        var root = ParseOr(toks, ref p);
        if (toks[p].Kind != K.End)
            throw new FormatException($"位置 {toks[p].Pos + 1}：多余的内容「{toks[p].Text}」（括号不匹配或运算符缺操作数）");
        return Eval(root, resolve, compare);
    }

    /// <summary>保存校验：只查语法（括号配对/运算符有操作数/字面量闭合/无非法字符），不取变量值（引用取数在运行期）。
    /// null=通过；否则返回带位置的错误说明（直接可示给用户）。</summary>
    public static string? DryRun(string expression)
    {
        if (string.IsNullOrWhiteSpace(expression)) return "触发条件为空（插入变量与运算符组合，或切「定时器」页签）";
        try
        {
            var toks = Tokenize(expression);
            var p = 0;
            ParseOr(toks, ref p);
            if (toks[p].Kind != K.End)
                throw new FormatException($"位置 {toks[p].Pos + 1}：多余的内容「{toks[p].Text}」（括号不匹配或运算符缺操作数）");
            return null;
        }
        catch (FormatException ex)
        {
            return ex.Message;
        }
    }

    /// <summary>条件判断专用保存校验（20261231 用户指令）：if/elif 行的表达式最终必须出 bool——
    /// 语法（DryRun 同口径）+ 根节点类型判定。bool=逻辑组合（&&/||/!）、比较（== != &gt; &gt;= &lt; &lt;= 包含 不包含 正则匹配）、
    /// 或裸变量引用（{3.Ok} 单写=为真，运行期按 Truthy 口径）；非 bool=裸字面量（数字/字符串/裸词）或裸算术
    /// （如 ({a}+1) 单独成句，运行期本就 fail-closed）——这两类在保存时直接拦截，给出加比较符的提示。
    /// null=通过；否则=带位置的错误说明。</summary>
    public static string? DryRunBool(string expression)
    {
        if (string.IsNullOrWhiteSpace(expression)) return "条件表达式为空（插入条件变量与计算符号组合）";
        try
        {
            var toks = Tokenize(expression);
            var p = 0;
            var root = ParseOr(toks, ref p);
            if (toks[p].Kind != K.End)
                throw new FormatException($"位置 {toks[p].Pos + 1}：多余的内容「{toks[p].Text}」（括号不匹配或运算符缺操作数）");
            return IsBoolNode(root) ? null
                : "条件表达式最终不是布尔值——请加比较符（== != > >= < <= 包含 不包含 正则匹配）或逻辑组合（&& || !）"
                + "，例如 ({1.Ok} == '1')；只判断布尔变量时可单写 {3.Ok}";
        }
        catch (FormatException ex)
        {
            return ex.Message;
        }
    }

    /// <summary>根节点是否布尔型：逻辑/比较=true；裸变量=true（{3.Ok} 为真口径）；裸字面量/裸算术=false。</summary>
    private static bool IsBoolNode(Node n) => n switch
    {
        LogicNode => true,
        CmpNode => true,
        ArithNode => false,
        OperandNode o => o.Kind == K.Var,
        _ => false,
    };

    private static bool Eval(Node node, Func<string, string> resolve, Func<string, string, string, bool> compare) => node switch
    {
        LogicNode l => l.Op == "!"
            ? !Eval(l.L, resolve, compare)
            : l.Op == "&&" ? Eval(l.L, resolve, compare) && Eval(l.R!, resolve, compare)
            : Eval(l.L, resolve, compare) || Eval(l.R!, resolve, compare),
        CmpNode c => EvalCompare(c.Op, Value(c.L, resolve), Value(c.R, resolve), compare),
        // 裸算术（如 ({a}+1) 单写）不是布尔条件——fail-closed 报错而非静默不成立（轮询超时难排查）
        ArithNode => throw new FormatException("算术结果不能单独作为条件——须参与比较，如 ({a}+1) > 3"),
        _ => Truthy(((OperandNode)node).Kind, Value(node, resolve)),
    };

    /// <summary>算术求值（20261229 计算符号指令）：操作数须数值（不变文化解析），结果 0.### 文本回传比较层；
    /// 非数值/除零=FormatException fail-closed（运行期错误，Runner 包装=任务失败）。</summary>
    private static string Arith(string op, string l, string? r)
    {
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        if (!double.TryParse(l, System.Globalization.NumberStyles.Float, inv, out var lv))
            throw new FormatException($"算术运算「{op}」需要数值操作数：得到 '{l}'");
        if (op == "neg") return (-lv).ToString("0.###", inv);
        if (!double.TryParse(r, System.Globalization.NumberStyles.Float, inv, out var rv))
            throw new FormatException($"算术运算「{op}」需要数值操作数：得到 '{r}'");
        var v = op switch
        {
            "+" => lv + rv,
            "-" => lv - rv,
            "*" => lv * rv,
            "%" => lv % rv,
            "/" => rv == 0 ? throw new FormatException("算术运算「/」除数为 0") : lv / rv,
            _ => throw new FormatException($"内部错误：未知算术符 {op}"),
        };
        return v.ToString("0.###", inv);
    }

    /// <summary>比较求值回落链（与 Runner 结构化条件同序）：为真/为假/不包含/正则匹配 先判（TriggerCondEval 单源），
    /// 其余（= ≠ > ≥ < ≤）回落比较委托（Auto 口径）。</summary>
    private static bool EvalCompare(string op, string left, string right, Func<string, string, string, bool> compare)
        => TriggerCondEval.TryEvalTriggerOp(op, left, right) ?? compare(op, left, right);

    /// <summary>操作数取值：Var=整段委托替换；字面量=文本（数字保留原样文本，比较层按 Auto 口径解析）；
    /// 算术节点=递归取值后代入 Arith（非数值/除零 fail-closed）。</summary>
    private static string Value(Node node, Func<string, string> resolve) => node switch
    {
        OperandNode o when o.Kind == K.Var => resolve(o.Text),
        OperandNode o => o.Text,
        ArithNode a => Arith(a.Op, Value(a.L, resolve), a.R is null ? null : Value(a.R, resolve)),
        _ => throw new InvalidOperationException("内部错误：非操作数节点取值"),
    };

    /// <summary>裸操作数的"为真"口径：True=成立、False/非布尔（含数字/文本）=不成立（轮询继续等，不判失败）。</summary>
    private static bool Truthy(K kind, string value) => kind != K.Var || (bool.TryParse(value, out var b) && b);
}
