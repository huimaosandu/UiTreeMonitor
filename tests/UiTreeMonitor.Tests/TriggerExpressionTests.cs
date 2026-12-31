// 20261229 触发器条件表达式（用户重设计："触发条件=多行输入+插入变量与计算符号"，运算符用符号不用文字）：
// · TriggerExpression：符号逻辑 && || ! ( )（∩ ∪ 同义）、算术 + - * / % 与一元负号（20261229 计算符号指令）、
//   比较 == != > >= < <= + 保留短词 包含/不包含/正则匹配、裸布尔操作数=为真、解析 fail-closed 带位置、DryRun 只查语法不取值。
// · 比较契约单源=TriggerCondEval.Compare（自 Runner 收编，条件步骤/结构化条件/表达式三路共用）。
// · GeneralTriggerSpec.Expression：非空=唯一条件源；Runner 轮询走表达式求值（旧版结构化条件路径不变）。
using System;
using System.Collections.Generic;
using UiTreeMonitor.Core.Models;
using UiTreeMonitor.Core.Tasks;
using Xunit;

public class TriggerExpressionTests
{
    private static StepNode MakeSetVar(string name, string value) => new() { Kind = StepKinds.SetVar, VarName = name, VarValue = value };

    private static TaskRunSnapshot RunToTerminal(RecordingTaskRunner runner)
    {
        var deadline = DateTime.Now.AddSeconds(10);
        runner.Start();
        while (runner.Snapshot.State is RecTaskRunState.Pending or RecTaskRunState.Running
               or RecTaskRunState.WaitingTrigger or RecTaskRunState.WaitingTimer)
        {
            if (DateTime.Now > deadline) throw new TimeoutException("回放 10 秒未到终态");
            System.Threading.Thread.Sleep(20);
        }
        return runner.Snapshot;
    }

    private static RecordingTaskRunner NewRunner(params StepNode[] steps) => new(
        new RecordingTask { Name = "触发表达式回归", Steps = new List<StepNode>(steps) }, _ => null);

    /// <summary>测试取数：{名}→字典值；未知引用抛错（与 Runner.SubstituteText 同 fail-closed 口径）。</summary>
    private static string Resolve(string reference)
    {
        var name = reference.Trim('{', '}');
        return Vars.TryGetValue(name, out var v) ? v
            : throw new InvalidOperationException($"变量 {reference} 不存在");
    }

    private static readonly Dictionary<string, string> Vars = new(StringComparer.Ordinal);

    private static bool Eval(string expr) => TriggerExpression.Evaluate(expr, Resolve, (op, l, r) => TriggerCondEval.Compare(op, l, r));

    // ==== 求值 ====

    [Fact]
    public void Eval_BareBoolOperand_IsTruthy()
    {
        Vars["ok"] = "True";
        Assert.True(Eval("{ok}"));
        Vars["ok"] = "False";
        Assert.False(Eval("{ok}"));
        Vars["ok"] = "abc"; // 非布尔=不成立（轮询继续等，不判失败）
        Assert.False(Eval("{ok}"));
    }

    [Fact]
    public void Eval_Not_And_Or_WithParentheses()
    {
        Vars["a"] = "True"; Vars["b"] = "False"; Vars["c"] = "True";
        Assert.True(Eval("({a}) && ({c})"));
        Assert.False(Eval("({a}) && ({b})"));
        Assert.True(Eval("({a}) || ({b})"));
        Assert.True(Eval("!({b})"));
        Assert.True(Eval("({b}) || (({a}) && ({c}))")); // 括号显式分组
        Assert.True(Eval("({a}) ∩ ({c})"));            // ∩ = &&
        Assert.True(Eval("({b}) ∪ ({c})"));            // ∪ = ||
        Assert.False(Eval("!({a}) && ({c})"));         // ! 优先于 &&
    }

    [Fact]
    public void Eval_Comparisons_Symbolic_And_WordOps()
    {
        Vars["n"] = "10"; Vars["s"] = "任务成功"; Vars["d"] = "3.14";
        Assert.True(Eval("{n} > 5"));
        Assert.False(Eval("{n} <= 5"));
        Assert.True(Eval("{n} >= 10"));
        Assert.True(Eval("{n} == 10"));
        Assert.True(Eval("{n} != 9"));
        Assert.True(Eval("{s} 包含 成功"));                 // 裸词=字符串字面量
        Assert.False(Eval("{s} 包含 失败"));
        Assert.True(Eval("{s} 不包含 失败"));
        Assert.True(Eval("{s} 正则匹配 '任务.+'"));         // 引号字符串
        Assert.True(Eval("{d} < 3.5"));
        Assert.True(Eval("({n} > 5) && ({s} 包含 成功)")); // 比较+逻辑组合（用户原话场景）
    }

    [Fact]
    public void Eval_AutoCompare_NumericStringsNotTextOrdering()
    {
        Vars["x"] = "10"; Vars["y"] = "9";
        Assert.True(Eval("{x} > {y}")); // Auto：双侧数值按数值比（文本序会得 10<9）
    }

    [Fact]
    public void Eval_UndefinedReference_Propagates()
    {
        Vars.Clear();
        Assert.Throws<InvalidOperationException>(() => Eval("{ghost}")); // 引用取数错误上抛（Runner 侧=任务失败）
    }

    // ==== 算术（20261229 计算符号指令："计算"=加减乘除等常用计算符号）====

    [Fact]
    public void Eval_Arithmetic_Precedence_Parens_Vars()
    {
        Vars["a"] = "7";
        Assert.True(Eval("2+3*4 == 14"));          // 乘除优先于加减
        Assert.True(Eval("(2+3)*4 == 20"));        // 括号分组（括号同时服务布尔/算术）
        Assert.True(Eval("10/4 == 2.5"));          // 除法小数
        Assert.True(Eval("10 % 3 == 1"));          // 取余
        Assert.True(Eval("({a}+1) == 8"));         // 变量参与算术
        Assert.True(Eval("({a}-1)*2 == 12"));
        Assert.True(Eval("(-{a}+2) == -5"));       // 一元负号（变量/字面量两侧）
        Assert.False(Eval("{a}+1 == 9"));          // 加减优先级低于比较：先算 7+1 再 == 9
    }

    [Fact]
    public void Eval_Arithmetic_NonNumeric_And_DivZero_FailClosed()
    {
        Vars["s"] = "abc";
        Assert.Throws<FormatException>(() => Eval("{s}+1 == 1"));  // 非数值操作数
        Assert.Throws<FormatException>(() => Eval("10/0 == 0"));   // 除零
        Assert.Throws<FormatException>(() => Eval("({a}+1)"));     // 裸算术=不是布尔条件（报错而非静默不成立）
    }

    [Fact]
    public void DryRun_Arithmetic_ValidSyntax_ReturnsNull()
    {
        Assert.Null(TriggerExpression.DryRun("({a}+1)*2 > 10"));
        Assert.Null(TriggerExpression.DryRun("{a} - -5 == 3"));
        Assert.Null(TriggerExpression.DryRun("({n} % 2) == 0 && ({n}/2 > 5)"));
    }

    // ==== DryRun（保存校验）：语法错误带位置 ====

    [Fact]
    public void DryRun_ValidExpressions_ReturnNull()
    {
        Assert.Null(TriggerExpression.DryRun("({1.Ok}) && {2.Result} 包含 '成功'"));
        Assert.Null(TriggerExpression.DryRun("!({ok}) || ({n} > 10)"));
        Assert.Null(TriggerExpression.DryRun("{ok}"));
    }

    [Fact]
    public void DryRun_SyntaxErrors_PositionReported()
    {
        Assert.Contains("位置", TriggerExpression.DryRun("({ok} &&")!);              // 括号未闭+意外结束
        Assert.Contains("缺少右操作数", TriggerExpression.DryRun("{a} ==" )!);
        Assert.Contains("多余的内容", TriggerExpression.DryRun("{a})" )!);           // 多余右括号
        Assert.Contains("单引号", TriggerExpression.DryRun("{a} 包含 '未闭合" )!);
        Assert.Contains("无法识别的字符", TriggerExpression.DryRun("{a} ? {b}" )!);
        Assert.NotNull(TriggerExpression.DryRun("   "));                            // 空条件
    }

    // ==== DryRunBool（20261231 条件判断：if/elif 行必须最终出 bool）====

    [Fact]
    public void DryRunBool_ComparisonAndLogic_ReturnNull()
    {
        Assert.Null(TriggerExpression.DryRunBool("{1.Ok} == '1'"));                 // 比较
        Assert.Null(TriggerExpression.DryRunBool("({total} > 10) && ({v} 包含 'ok')")); // 逻辑组合
        Assert.Null(TriggerExpression.DryRunBool("!({ok})"));                       // 一元非
        Assert.Null(TriggerExpression.DryRunBool("({a}+1)*2 > 10"));                // 算术参与比较
    }

    [Fact]
    public void DryRunBool_BareBoolVar_Allowed()
    {
        Assert.Null(TriggerExpression.DryRunBool("{3.Ok}")); // 裸布尔变量=为真口径（Truthy）
    }

    [Fact]
    public void DryRunBool_BareLiteralOrArith_Rejected()
    {
        Assert.Contains("不是布尔值", TriggerExpression.DryRunBool("123")!);         // 裸数字
        Assert.Contains("不是布尔值", TriggerExpression.DryRunBool("'hello'")!);     // 裸字符串
        Assert.Contains("不是布尔值", TriggerExpression.DryRunBool("hello")!);       // 裸词
        Assert.Contains("不是布尔值", TriggerExpression.DryRunBool("({a}+1)")!);     // 裸算术单独成句
        Assert.Contains("不是布尔值", TriggerExpression.DryRunBool("true")!);        // 裸词字面量（无真布尔关键字）
    }

    [Fact]
    public void DryRunBool_EmptyOrSyntaxError_Reported()
    {
        Assert.NotNull(TriggerExpression.DryRunBool("   "));
        Assert.Contains("位置", TriggerExpression.DryRunBool("({a} ==")!);           // 语法错误仍带位置
    }

    // ==== Runner 端到端：表达式触发 ====

    [Fact]
    public void Runner_TriggerExpression_FiresOnTrue()
    {
        // 1) setvar a=OK → 2) 触发器表达式 ({1.Ok}) && ({a} == 'OK') → 子步骤 fired=1
        var trigger = new StepNode { Kind = StepKinds.Trigger };
        trigger.GeneralTrigger = new GeneralTriggerSpec
        {
            TimeoutSec = 5, PollIntervalMs = 50,
            Expression = "({1.Ok}) && ({a} == 'OK')",
        };
        trigger.Children.Add(MakeSetVar("fired", "1"));

        var runner = NewRunner(MakeSetVar("a", "OK"), trigger);
        RunToTerminal(runner);

        Assert.Equal("1", runner.Variables["fired"]);
    }

    [Fact]
    public void Runner_TriggerExpression_BadSyntaxAtRuntime_FailsClosed()
    {
        // 保存校验被绕过（手改任务文件）时运行期也要兜住：语法错误=任务失败且报错可定位
        var trigger = new StepNode { Kind = StepKinds.Trigger };
        trigger.GeneralTrigger = new GeneralTriggerSpec { TimeoutSec = 5, PollIntervalMs = 50, Expression = "({ok} &&" };
        var runner = NewRunner(trigger);
        var snap = RunToTerminal(runner);

        Assert.Equal(RecTaskRunState.Failed, snap.State);
        Assert.Contains("触发器表达式", snap.LastError);
    }

    // ==== 模型：Expression 字段 ====

    [Fact]
    public void Model_ExpressionSummary_TruncatedAndJsonRoundTrip()
    {
        var g = new GeneralTriggerSpec { Expression = new string('x', 100) };
        Assert.Contains("…", g.Summary()); // 长表达式截断
        Assert.DoesNotContain("∧", g.Summary()); // 表达式版不再拼结构化条件

        var task = new RecordingTask
        {
            Name = "t",
            Steps = new List<StepNode> { new() { Kind = StepKinds.Trigger, GeneralTrigger = new GeneralTriggerSpec { Expression = "({1.Ok}) && ({a} == 'x')" } } },
        };
        var json = System.Text.Json.JsonSerializer.Serialize(task);
        var back = System.Text.Json.JsonSerializer.Deserialize<RecordingTask>(json)!;
        Assert.Equal("({1.Ok}) && ({a} == 'x')", back.Steps[0].GeneralTrigger!.Expression);
        Assert.Empty(back.Steps[0].GeneralTrigger!.Conditions);

        // 旧任务 JSON 无 expression 字段 → 默认空（走结构化条件路径）
        var legacy = RecordingTask.FromJson("""
{"name":"旧","mode":"uia","steps":[{"kind":"trigger","generalTrigger":{"timeoutSec":5,"pollIntervalMs":50,"conditions":[{"source":"var","expression":"{1.Ok}","op":"为真"}]}}]}
""");
        Assert.Equal("", legacy!.Steps[0].GeneralTrigger!.Expression);
        Assert.Single(legacy.Steps[0].GeneralTrigger!.Conditions);
    }
}
