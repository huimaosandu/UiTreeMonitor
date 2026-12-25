// 20261225 触发器"触发变量+触发条件"重构回归：
// · StepVarCatalog：步骤产出变量目录（基础变量 结果/成功/开始时间/结束时间 + 步骤特有 + 步骤序号），供编辑器变量下拉按步骤筛选
// · {N.成功}/{N.开始时间}/{N.结束时间} 步骤寻址同族扩展（{N.结果} 既有契约不破）
// · 触发器新运算符：为真/为假/不包含/正则匹配（TriggerOps + TriggerCondEval.TryEvalTriggerOp）
// · 触发器变量条件引用步骤字段（Expression="{1.成功}" Op=为真 端到端触发）
using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using UiTreeMonitor.Core.Models;
using UiTreeMonitor.Core.Tasks;
using Xunit;

public class TriggerVarRedesignTests
{
    private static StepNode MakeSetVar(string name, string value) => new() { Kind = StepKinds.SetVar, VarName = name, VarValue = value };
    private static StepNode MakeCalc(string name, string expr) => new() { Kind = StepKinds.Calc, VarName = name, CalcExpression = expr };
    private static StepNode MakeReadValue(string name) => new() { Kind = StepKinds.ReadValue, VarName = name };
    private static StepNode MakeDelay(int ms) => new() { Kind = StepKinds.Delay, DelayMs = ms };

    private static StepNode MakeLoop(int count, params StepNode[] children)
    {
        var node = new StepNode { Kind = StepKinds.Loop, LoopCount = count, LoopIntervalMs = 0 };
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
        new RecordingTask { Name = "触发变量重构回归", Steps = new List<StepNode>(steps) }, _ => null);

    // ==== StepVarCatalog：目录构建 ====

    [Fact]
    public void Build_Numbering_MatchesTreeDisplay()
    {
        var loop = MakeLoop(2, MakeCalc("x", "1"));
        var steps = new List<StepNode> { MakeDelay(1), loop, MakeDelay(1) };

        var cat = StepVarCatalog.Build(steps, stopAt: null);

        Assert.Contains(cat, e => e.StepPos == "1" && e.Insert == "{1.成功}");
        Assert.Contains(cat, e => e.StepPos == "2" && e.Insert == "{2.成功}");
        Assert.Contains(cat, e => e.StepPos == "2.1" && e.Insert == "{2.1.成功}");
        Assert.Contains(cat, e => e.StepPos == "3" && e.Insert == "{3.成功}");
    }

    [Fact]
    public void Build_EveryStepHasBaseVars_WithKinds()
    {
        var steps = new List<StepNode> { MakeDelay(1) };
        var cat = StepVarCatalog.Build(steps, stopAt: null);

        foreach (var field in new[] { "结果", "成功", "开始时间", "结束时间" })
        {
            var e = Assert.Single(cat, x => x.StepPos == "1" && x.VarLabel == field);
            Assert.Equal($"{{1.{field}}}", e.Insert);
        }
        Assert.Equal(StepVarKind.Text, cat.First(e => e.VarLabel == "结果").Kind);
        Assert.Equal(StepVarKind.Bool, cat.First(e => e.VarLabel == "成功").Kind);
        Assert.Equal(StepVarKind.Time, cat.First(e => e.VarLabel == "开始时间").Kind);
        Assert.Equal(StepVarKind.Time, cat.First(e => e.VarLabel == "结束时间").Kind);
    }

    [Fact]
    public void Build_LoopAddsRoundsVar()
    {
        var steps = new List<StepNode> { MakeLoop(3) };
        var cat = StepVarCatalog.Build(steps, stopAt: null);

        var e = Assert.Single(cat, x => x.StepPos == "1" && x.VarLabel == "结束轮次");
        Assert.Equal(StepVarKind.Number, e.Kind);
        Assert.Equal("{loopRounds}", e.Insert);
    }

    [Fact]
    public void Build_ProducedVars_ByKind()
    {
        var monitor = new StepNode
        {
            Kind = StepKinds.Monitor, VarName = "depth",
            Monitor = new MonitorStepSpec { VarNames = { "", "depth2" } }, // 显式模式：第2条产出 depth2（首条空名不存）
        };
        var prompt = new StepNode { Kind = StepKinds.Prompt, PromptMode = PromptModes.Number, VarName = "answer" };
        var steps = new List<StepNode> { MakeReadValue("raw"), MakeCalc("d", "{raw} * 2"), monitor, prompt, MakeSetVar("tag", "v") };

        var cat = StepVarCatalog.Build(steps, stopAt: null);

        Assert.Contains(cat, e => e.Insert == "{raw}" && e.Kind == StepVarKind.Text && e.StepPos == "1");
        Assert.Contains(cat, e => e.Insert == "{d}" && e.Kind == StepVarKind.Number && e.StepPos == "2");
        Assert.Contains(cat, e => e.Insert == "{depth2}" && e.StepPos == "3"); // 显式空名不落值 → 不进目录
        Assert.DoesNotContain(cat, e => e.Insert == "{depth}" && e.StepPos == "3");
        Assert.Contains(cat, e => e.Insert == "{answer}" && e.Kind == StepVarKind.Number && e.StepPos == "4");
        Assert.Contains(cat, e => e.Insert == "{tag}" && e.Kind == StepVarKind.Text && e.StepPos == "5");
    }

    [Fact]
    public void Build_StopsAtCurrent_ExcludesSelfAndLater()
    {
        var cur = MakeCalc("mine", "1");
        var steps = new List<StepNode> { MakeReadValue("early"), cur, MakeReadValue("late") };

        var cat = StepVarCatalog.Build(steps, stopAt: cur);

        Assert.Contains(cat, e => e.Insert == "{early}");
        Assert.DoesNotContain(cat, e => e.Insert == "{mine}");   // 自己的产出在自己执行前不可用
        Assert.DoesNotContain(cat, e => e.Insert == "{late}");
        Assert.DoesNotContain(cat, e => e.StepPos == "3");        // 后续步骤整段排除
    }

    [Fact]
    public void Build_SkipsDisabledSteps()
    {
        var off = new StepNode { Kind = StepKinds.ReadValue, VarName = "off", IsEnabled = false };
        var steps = new List<StepNode> { off, MakeReadValue("on") };

        var cat = StepVarCatalog.Build(steps, stopAt: null);

        Assert.DoesNotContain(cat, e => e.Insert == "{off}");
        Assert.Contains(cat, e => e.Insert == "{on}");
        Assert.Contains(cat, e => e.StepPos == "2"); // 编号仍按树位置（含禁用位），后续步骤序号=2
    }

    // ==== {N.字段} 步骤寻址同族扩展 ====

    [Fact]
    public void StepFieldPattern_MatchesAllFourFields()
    {
        foreach (var (text, idx, field) in new[]
        {
            ("{1.结果}", "1", "结果"), ("{2.3.成功}", "2.3", "成功"),
            ("{10.开始时间}", "10", "开始时间"), ("{1.1.结束时间}", "1.1", "结束时间"),
        })
        {
            var m = TaskExpression.StepResultPattern.Match(text);
            Assert.True(m.Success, $"{text} 应匹配");
            Assert.Equal(idx, m.Groups[1].Value);
            Assert.Equal(field, m.Groups[2].Value);
        }
        // 非字段/非数字序号不匹配（普通 {变量} 走 VarPattern，不抢）
        Assert.False(TaskExpression.StepResultPattern.IsMatch("{abc.结果}"));
        Assert.False(TaskExpression.StepResultPattern.IsMatch("{1.轮次}"));
        Assert.False(TaskExpression.StepResultPattern.IsMatch("{x}"));
    }

    [Fact]
    public void Substitute_StepFields_EndToEnd()
    {
        // 1) setvar 成功 → 2) setvar 引用 {1.成功} 与 {1.开始时间}
        var echo = MakeSetVar("echo", "ok={1.成功} t={1.开始时间}");
        var runner = NewRunner(MakeSetVar("a", "5"), echo);
        RunToTerminal(runner);

        Assert.True(runner.Variables.ContainsKey("echo"));
        Assert.Matches(@"^ok=True t=\d{2}:\d{2}:\d{2}", runner.Variables["echo"]); // 时间=HH:mm:ss 开头（当日时刻）
    }

    [Fact]
    public void Substitute_StepField_UndefinedStep_FailClosed()
    {
        // 引用不存在序号：任务失败且报错指明序号（与 {N.结果} 同 fail-closed 口径）
        var runner = NewRunner(MakeSetVar("a", "x={9.成功}"));
        var snap = RunToTerminal(runner);

        Assert.Equal(RecTaskRunState.Failed, snap.State);
    }

    [Fact]
    public void Substitute_StepField_NotYetExecuted_FailClosed()
    {
        // 自引用：执行中 {1.成功} 尚未落账 → fail-closed（绝不静默空串）
        var runner = NewRunner(MakeSetVar("a", "self={1.成功}"));
        var snap = RunToTerminal(runner);

        Assert.Equal(RecTaskRunState.Failed, snap.State);
    }

    // ==== 触发器新运算符 ====

    [Fact]
    public void TryEvalTriggerOp_BoolAndText()
    {
        // 为真/为假（True/False 解析失败=不满足，不抛）
        Assert.True(TriggerCondEval.TryEvalTriggerOp(TriggerOps.IsTrue, "True", "")!.Value);
        Assert.True(TriggerCondEval.TryEvalTriggerOp(TriggerOps.IsTrue, "true", "")!.Value);
        Assert.False(TriggerCondEval.TryEvalTriggerOp(TriggerOps.IsTrue, "False", "")!.Value);
        Assert.False(TriggerCondEval.TryEvalTriggerOp(TriggerOps.IsTrue, "abc", "")!.Value); // 非布尔值≠为真
        Assert.True(TriggerCondEval.TryEvalTriggerOp(TriggerOps.IsFalse, "False", "")!.Value);

        // 不包含 / 正则匹配
        Assert.True(TriggerCondEval.TryEvalTriggerOp(TriggerOps.NotContains, "hello", "xyz")!.Value);
        Assert.False(TriggerCondEval.TryEvalTriggerOp(TriggerOps.NotContains, "hello", "ell")!.Value);
        Assert.True(TriggerCondEval.TryEvalTriggerOp(TriggerOps.Regex, "123", @"^\d+$")!.Value);
        Assert.False(TriggerCondEval.TryEvalTriggerOp(TriggerOps.Regex, "12a", @"^\d+$")!.Value);

        // 既有运算符返回 null → 调用方回落 CompareOperands
        Assert.Null(TriggerCondEval.TryEvalTriggerOp(ConditionOps.Equal, "1", "1"));
        Assert.Null(TriggerCondEval.TryEvalTriggerOp(ConditionOps.Contains, "ab", "b"));
    }

    // ==== 端到端：触发器引用步骤字段（变量条件） ====

    [Fact]
    public void GeneralTrigger_StepFieldCondition_Fires()
    {
        // 1) setvar 成功 → 2) 触发器：{1.成功} 为真 → 子步骤 setvar fired=1
        var trigger = new StepNode { Kind = StepKinds.Trigger };
        trigger.GeneralTrigger = new GeneralTriggerSpec
        {
            TimeoutSec = 5, PollIntervalMs = 50,
            Conditions = { new TriggerCondition { Source = TriggerSources.Var, Expression = "{1.成功}", Op = TriggerOps.IsTrue } },
        };
        trigger.Children.Add(MakeSetVar("fired", "1"));

        var runner = NewRunner(MakeSetVar("a", "5"), trigger);
        RunToTerminal(runner);

        Assert.Equal("1", runner.Variables["fired"]);
    }

    [Fact]
    public void JsonRoundTrip_TriggerCondition_NewOps()
    {
        var cond = new TriggerCondition { Source = TriggerSources.Var, Expression = "{1.成功}", Op = TriggerOps.Regex, Threshold = @"^\d+$" };
        var json = System.Text.Json.JsonSerializer.Serialize(new RecordingTask
        {
            Name = "t",
            Steps = new List<StepNode> { new() { Kind = StepKinds.Trigger, GeneralTrigger = new GeneralTriggerSpec { Conditions = { cond } } } },
        });
        var back = System.Text.Json.JsonSerializer.Deserialize<RecordingTask>(json)!;
        var c2 = back.Steps[0].GeneralTrigger!.Conditions[0];
        Assert.Equal(TriggerOps.Regex, c2.Op); // 存储值即 JSON 值（中文运算符与 ConditionOps.Contains="包含" 同先例）
        Assert.Equal("{1.成功}", c2.Expression);
        Assert.Equal(@"^\d+$", c2.Threshold);
    }
}
