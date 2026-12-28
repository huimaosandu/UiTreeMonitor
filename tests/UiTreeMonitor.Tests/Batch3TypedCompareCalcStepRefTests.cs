// 20261223 批3 回归：项6 类型化比较（数值/文本/忽略大小写/布尔，显式类型 fail-closed，Auto=旧行为）
//             + Calc 扩展（& 拼接 / abs·round·len / true·false 字面量 / 结果类型进 RunResult）
//             + 项10 {N.Result} 步骤寻址（正例 / 序号不存在 fail-closed / 引用未执行步骤 fail-closed / 旧中文字段不兼容）。
using System;
using System.Collections.Generic;
using UiTreeMonitor.Core.Models;
using UiTreeMonitor.Core.Tasks;
using Xunit;

public class Batch3TypedCompareCalcStepRefTests
{
    private static StepNode MakeSetVar(string name, string value) => new() { Kind = StepKinds.SetVar, VarName = name, VarValue = value };

    private static StepNode MakeCalc(string name, string expr) => new() { Kind = StepKinds.Calc, VarName = name, CalcExpression = expr };

    private static StepNode MakeCondition(string left, string op, string right, string mode, params StepNode[] children)
    {
        var node = new StepNode { Kind = StepKinds.Condition, ConditionLeft = left, ConditionOp = op, ConditionRight = right, ConditionMode = mode };
        node.Children.AddRange(children);
        return node;
    }

    /// <summary>同步等待回放到终态（Runner 跑在后台 STA 线程）。</summary>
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
        new RecordingTask { Name = "批3回归", Steps = new List<StepNode>(steps) }, _ => null);

    // ==== 项6：TaskExpression 类型化表达式 ====

    [Fact]
    public void EvalAny_ConcatMixesTypes_AsText()
    {
        var v = TaskExpression.EvalAny("'共 ' & 3 & ' 件，' & true");
        Assert.Equal("共 3 件，True", v); // & 任意类型 TextOf 相连；bool → True
        Assert.IsType<string>(v);
    }

    [Fact]
    public void EvalAny_ConcatLowestPrecedence()
    {
        Assert.Equal("2x", TaskExpression.EvalAny("1 + 1 & 'x'")); // & 低于 +：先算术后拼接
    }

    [Fact]
    public void EvalAny_Functions_AbsRoundLen()
    {
        Assert.Equal(4.0, TaskExpression.EvalAny("abs(0 - 4)"));
        Assert.Equal(3.0, TaskExpression.EvalAny("round(2.5)")); // AwayFromZero：2.5 → 3（不是银行家舍入的 2）
        Assert.Equal(2.35, TaskExpression.EvalAny("round(2.351, 2)"));
        Assert.Equal(2.0, TaskExpression.EvalAny("len('成功')")); // 裸标识词按文本
        Assert.Equal(3.0, TaskExpression.EvalAny("len(abc)"));
    }

    [Fact]
    public void EvalAny_BoolLiterals_CaseInsensitive()
    {
        Assert.IsType<bool>(TaskExpression.EvalAny("true"));
        Assert.True((bool)TaskExpression.EvalAny("TRUE"));
        Assert.False((bool)TaskExpression.EvalAny("False"));
    }

    [Fact]
    public void EvalAny_QuotedStrings_ReturnText()
    {
        Assert.Equal("10", TaskExpression.EvalAny("'10'")); // 引号内按文本——不参与算术
        Assert.Equal("a\"b", TaskExpression.EvalAny("'a\"b'"));
    }

    [Fact]
    public void Eval_NonNumericResult_ThrowsWithKindHint()
    {
        Assert.Throws<InvalidOperationException>(() => TaskExpression.Eval("'a' & 'b'")); // 文本结果不能当数值用
        Assert.Throws<InvalidOperationException>(() => TaskExpression.Eval("true"));
    }

    // ==== 项6：Runner 条件步骤类型化比较 ====

    [Fact]
    public void Runner_Condition_NumberMode_TenGreaterThanNine()
    {
        var cond = MakeCondition("10", ConditionOps.Greater, "9", CompareModes.Number, MakeSetVar("met", "1"));
        var runner = NewRunner(cond);
        var snap = RunToTerminal(runner);

        Assert.Equal(RecTaskRunState.Completed, snap.State);
        Assert.True(runner.Variables.ContainsKey("met")); // 数值口径 10>9 成立 → 子步骤执行
    }

    [Fact]
    public void Runner_Condition_TextMode_TenLessThanNine_Lexicographic()
    {
        // 文本模式按字典序："10" < "9"（'1'<'9'）→ Greater 不成立，子步骤跳过（项6 验收原例）
        var cond = MakeCondition("10", ConditionOps.Greater, "9", CompareModes.Text, MakeSetVar("met", "1"));
        var runner = NewRunner(cond);
        var snap = RunToTerminal(runner);

        Assert.Equal(RecTaskRunState.Completed, snap.State);
        Assert.False(runner.Variables.ContainsKey("met"));
        Assert.Contains("不满足", cond.RunResult);
    }

    [Fact]
    public void Runner_Condition_TextIgnoreCase_MatchesDifferentCase()
    {
        var runner = NewRunner(MakeSetVar("a", "ABC"),
            MakeCondition("{a}", ConditionOps.Equal, "abc", CompareModes.TextIgnoreCase, MakeSetVar("met", "1")),
            MakeCondition("{a}", ConditionOps.Equal, "abc", CompareModes.Text));
        var snap = RunToTerminal(runner);

        Assert.Equal(RecTaskRunState.Completed, snap.State);
        Assert.True(runner.Variables.ContainsKey("met")); // 忽略大小写命中
        // Text（区分大小写）不命中：第二条件无子步骤产物——用 met 只被第一条写入验证
        Assert.Contains("不满足", runner.Task.Steps[2].RunResult);
    }

    [Fact]
    public void Runner_Condition_BoolMode_FalseLessThanTrue()
    {
        var cond = MakeCondition("True", ConditionOps.Greater, "False", CompareModes.Bool, MakeSetVar("met", "1"));
        var runner = NewRunner(cond);
        var snap = RunToTerminal(runner);

        Assert.Equal(RecTaskRunState.Completed, snap.State);
        Assert.True(runner.Variables.ContainsKey("met")); // 排序口径 false < true
    }

    [Fact]
    public void Runner_Condition_NumberMode_Contains_FailsClosed()
    {
        var cond = MakeCondition("10", ConditionOps.Contains, "1", CompareModes.Number);
        var runner = NewRunner(cond);
        var snap = RunToTerminal(runner);

        Assert.Equal(RecTaskRunState.Failed, snap.State);
        Assert.Contains("「包含」只适用于文本比较", snap.LastError);
    }

    [Fact]
    public void Runner_Condition_BoolMode_NonBoolOperand_FailsClosed()
    {
        var cond = MakeCondition("10", ConditionOps.Greater, "9", CompareModes.Bool);
        var runner = NewRunner(cond);
        var snap = RunToTerminal(runner);

        Assert.Equal(RecTaskRunState.Failed, snap.State);
        Assert.Contains("布尔比较要求两侧都是 True/False", snap.LastError);
    }

    [Fact]
    public void Runner_Condition_AutoMode_KeepsOldBehavior()
    {
        // Auto（默认，旧任务 JSON 无 conditionMode 字段即此值）：双侧可解析数值按数值比 → 10>9 成立
        var cond = MakeCondition("10", ConditionOps.Greater, "9", CompareModes.Auto, MakeSetVar("met", "1"));
        var runner = NewRunner(cond);
        var snap = RunToTerminal(runner);

        Assert.Equal(RecTaskRunState.Completed, snap.State);
        Assert.True(runner.Variables.ContainsKey("met"));
    }

    [Fact]
    public void JsonRoundTrip_OldConditionWithoutMode_DefaultsAuto()
    {
        var json = """
{"name":"旧条件任务","mode":"uia","steps":[{"kind":"condition","conditionLeft":"10","conditionOp":"greater","conditionRight":"9"}]}
""";
        var loaded = RecordingTask.FromJson(json);

        Assert.NotNull(loaded);
        var node = Assert.Single(loaded!.Steps);
        Assert.Equal(CompareModes.Auto, node.ConditionMode); // 旧任务缺省=自动（旧行为不变）
    }

    // ==== 项6：Calc 扩展 ====

    [Fact]
    public void Runner_Calc_Concat_TextResultTypeInRunResult()
    {
        var runner = NewRunner(MakeSetVar("n", "3"), MakeCalc("label", "'共 ' & {n} & ' 件'"));
        var snap = RunToTerminal(runner);

        Assert.Equal(RecTaskRunState.Completed, snap.State);
        Assert.Equal("共 3 件", runner.Variables["label"]);
        Assert.Contains("（文本）", runner.Task.Steps[1].RunResult); // 结果类型标注
    }

    [Fact]
    public void Runner_Calc_Functions_NumericResult()
    {
        var runner = NewRunner(MakeCalc("v", "abs(0 - 4) + round(1.5)"));
        var snap = RunToTerminal(runner);

        Assert.Equal(RecTaskRunState.Completed, snap.State);
        Assert.Equal("6", runner.Variables["v"]); // 4 + 2（AwayFromZero）
        Assert.Contains("（数值）", runner.Task.Steps[0].RunResult);
    }

    [Fact]
    public void Runner_Calc_BoolLiteral_BoolResultTypeInRunResult()
    {
        var runner = NewRunner(MakeCalc("ok", "true"));
        var snap = RunToTerminal(runner);

        Assert.Equal(RecTaskRunState.Completed, snap.State);
        Assert.Equal("True", runner.Variables["ok"]);
        Assert.Contains("（布尔）", runner.Task.Steps[0].RunResult);
    }

    [Fact]
    public void Runner_Calc_UnknownFunction_FailsClosed()
    {
        var runner = NewRunner(MakeCalc("v", "sqrt(4)"));
        var snap = RunToTerminal(runner);

        Assert.Equal(RecTaskRunState.Failed, snap.State);
        Assert.Contains("未知函数", snap.LastError);
    }

    // ==== 项10：{N.Result} 步骤寻址（20261228 字段英文化，不留中文名别名） ====

    [Fact]
    public void Runner_StepResultRef_PriorStepResult_Substituted()
    {
        // 步骤 1 的 RunResult（"{a} = OK"）被步骤 2 以 {1.Result} 引用
        var runner = NewRunner(MakeSetVar("a", "OK"), MakeSetVar("b", "{1.Result}"));
        var snap = RunToTerminal(runner);

        Assert.Equal(RecTaskRunState.Completed, snap.State);
        Assert.Equal("{a} = OK", runner.Variables["b"]);
    }

    [Fact]
    public void Runner_StepResultRef_ChildIndexNumbering()
    {
        // 循环=步骤 1，其子步骤编号 1.1：循环外引用 {1.1.Result}（循环 RunResult="完成 1/1 轮"）
        var loop = new StepNode { Kind = StepKinds.Loop, LoopCount = 1, LoopIntervalMs = 0 };
        loop.Children.Add(MakeSetVar("in", "x"));
        var runner = NewRunner(loop, MakeSetVar("out", "{1.1.Result}"));

        Assert.Equal(RecTaskRunState.Completed, RunToTerminal(runner).State);
        Assert.Equal("{in} = x", runner.Variables["out"]);
    }

    [Fact]
    public void Runner_StepResultRef_NonexistentIndex_FailsClosed()
    {
        var runner = NewRunner(MakeSetVar("b", "{9.Result}"));
        var snap = RunToTerminal(runner);

        Assert.Equal(RecTaskRunState.Failed, snap.State);
        Assert.Contains("不存在", snap.LastError);
        Assert.Contains("插入/删除步骤后序号会漂移", snap.LastError);
    }

    [Fact]
    public void Runner_StepResultRef_OldChineseFieldName_LeftLiteral()
    {
        // 20261228 不留别名：旧任务的中文字段 {1.结果} 不再被步骤寻址识别——
        // 任何通道都不匹配的花括号文本按既有口径原样保留（不替换不报错），等价于普通字面量
        var runner = NewRunner(MakeSetVar("a", "OK"), MakeSetVar("b", "{1.结果}"));
        var snap = RunToTerminal(runner);

        Assert.Equal(RecTaskRunState.Completed, snap.State);
        Assert.Equal("{1.结果}", runner.Variables["b"]); // 原样字面量（不再解析为步骤字段）
    }

    [Fact]
    public void Runner_StepResultRef_NotYetExecuted_FailsClosed()
    {
        // 步骤 1 引用排在其后的步骤 2 的结果：尚未执行 → fail-closed（不静默空串）
        var runner = NewRunner(MakeSetVar("b", "{2.Result}"), MakeSetVar("a", "OK"));
        var snap = RunToTerminal(runner);

        Assert.Equal(RecTaskRunState.Failed, snap.State);
        Assert.Contains("尚未执行", snap.LastError);
    }

    [Fact]
    public void Runner_StepResultRef_InConditionOperand_Works()
    {
        // 项10 验收原例（字段英文化）：步骤 2 条件引用 {1.Result} 包含 成功 → 命中执行子步骤
        var runner = NewRunner(MakeSetVar("a", "成功"), MakeCondition("{1.Result}", ConditionOps.Contains, "成功", CompareModes.Auto, MakeSetVar("met", "1")));
        var snap = RunToTerminal(runner);

        Assert.Equal(RecTaskRunState.Completed, snap.State);
        Assert.True(runner.Variables.ContainsKey("met"));
    }
}
