// 20261223 批2 回归：项4 通用触发器 + 项5 响应动作（break/continue/stop 信号传播）+ 项11 循环变量。
// 模型契约：GeneralTriggerSpec/TriggerCondition 深拷贝、JSON 往返、旧任务 JSON 无 generalTrigger 字段=不重录；
// Runner 契约：break 提前退出且 loopRounds=提前值 / continue 跳轮 / stop 正常完成记账 /
//             嵌套循环 break 只退一层 / 并行组 break 只终止本分支 / 通用触发器 时间·变量条件·冷却重复模式。
using System;
using System.Collections.Generic;
using UiTreeMonitor.Core.Models;
using UiTreeMonitor.Core.Tasks;
using Xunit;

public class GeneralTriggerSignalLoopVarTests
{
    private static StepNode MakeDelay(int ms) => new() { Kind = StepKinds.Delay, DelayMs = ms };
    private static StepNode MakeSetVar(string name, string value) => new() { Kind = StepKinds.SetVar, VarName = name, VarValue = value };

    private static StepNode MakeLoop(int count, params StepNode[] children)
    {
        var node = new StepNode { Kind = StepKinds.Loop, LoopCount = count, LoopIntervalMs = 0 };
        node.Children.AddRange(children);
        return node;
    }

    private static StepNode MakeGenTrigger(Action<GeneralTriggerSpec>? cfg = null, params StepNode[] children)
    {
        var node = new StepNode { Kind = StepKinds.Trigger };
        var g = new GeneralTriggerSpec { TimeoutSec = 5, PollIntervalMs = 50 };
        cfg?.Invoke(g);
        node.GeneralTrigger = g;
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
        new RecordingTask { Name = "批2回归", Steps = new List<StepNode>(steps) }, _ => null);

    // ==== 模型契约（项4） ====

    [Fact]
    public void Clone_GeneralTrigger_DeepCopiesConditions()
    {
        var node = new StepNode { Kind = StepKinds.Trigger };
        node.GeneralTrigger = new GeneralTriggerSpec
        {
            Logic = TriggerLogic.Or,
            Not = true,
            Edge = TriggerEdges.Both,
            HoldMs = 120,
            CooldownMs = 300,
            TimeoutSec = 9,
            PollIntervalMs = 200,
            Conditions =
            {
                new TriggerCondition { Source = TriggerSources.Time, TimeMode = TriggerTimeModes.Interval, IntervalMs = 1500 },
                new TriggerCondition { Source = TriggerSources.Var, Expression = "{x}", Op = ConditionOps.Greater, Threshold = "3", CompareMode = CompareModes.Text },
            },
        };
        var copy = node.Clone();

        Assert.NotSame(node.GeneralTrigger, copy.GeneralTrigger);
        Assert.Equal(2, copy.GeneralTrigger!.Conditions.Count);
        Assert.NotSame(node.GeneralTrigger.Conditions[0], copy.GeneralTrigger.Conditions[0]); // 条件深拷贝
        Assert.Equal(TriggerLogic.Or, copy.GeneralTrigger.Logic);
        Assert.True(copy.GeneralTrigger.Not);
        Assert.Equal(TriggerEdges.Both, copy.GeneralTrigger.Edge);
        Assert.Equal(120, copy.GeneralTrigger.HoldMs);
        Assert.Equal(300, copy.GeneralTrigger.CooldownMs);
        Assert.Equal(9, copy.GeneralTrigger.TimeoutSec);
        Assert.Equal(200, copy.GeneralTrigger.PollIntervalMs);
        Assert.Equal(1500, copy.GeneralTrigger.Conditions[0].IntervalMs);
        Assert.Equal(ConditionOps.Greater, copy.GeneralTrigger.Conditions[1].Op);
        Assert.Equal(CompareModes.Text, copy.GeneralTrigger.Conditions[1].CompareMode); // 项6 批3：比较类型随 Clone
    }

    [Fact]
    public void JsonRoundTrip_GeneralTrigger_PreservesConfig()
    {
        var task = new RecordingTask
        {
            Name = "含通用触发器的任务",
            Steps = new List<StepNode>
            {
                MakeGenTrigger(g =>
                {
                    g.Logic = TriggerLogic.Or;
                    g.CooldownMs = 500;
                    g.Conditions.Add(new TriggerCondition { Source = TriggerSources.Var, Expression = "{a}", Op = ConditionOps.Less, Threshold = "10", CompareMode = CompareModes.TextIgnoreCase });
                }, MakeSetVar("b", "1")),
            },
        };
        var loaded = RecordingTask.FromJson(task.ToJson());

        Assert.NotNull(loaded);
        var node = Assert.Single(loaded!.Steps);
        Assert.Equal(StepKinds.Trigger, node.Kind);
        Assert.NotNull(node.GeneralTrigger);
        Assert.Equal(TriggerLogic.Or, node.GeneralTrigger!.Logic);
        Assert.Equal(500, node.GeneralTrigger.CooldownMs);
        var cond = Assert.Single(node.GeneralTrigger.Conditions);
        Assert.Equal(TriggerSources.Var, cond.Source);
        Assert.Equal("{a}", cond.Expression);
        Assert.Equal(ConditionOps.Less, cond.Op);
        Assert.Equal("10", cond.Threshold);
        Assert.Equal(CompareModes.TextIgnoreCase, cond.CompareMode); // 项6 批3：比较类型 JSON 往返
        Assert.Single(node.Children);
    }

    [Fact]
    public void JsonRoundTrip_OldTaskWithoutGeneralTrigger_StaysNull()
    {
        // 旧任务 JSON 无 generalTrigger 字段（批2 前录制）→ 反序列化 GeneralTrigger=null，走旧执行通道（不重录）
        var json = """
{"name":"旧任务","mode":"uia","steps":[{"kind":"trigger","route":"structure","trigger":{"elementSpec":"spec:v1|x","elementName":"e","property":"Value","condition":"Equals","expectedValue":"1","timeoutSec":5,"pollIntervalMs":300}}]}
""";
        var loaded = RecordingTask.FromJson(json);

        Assert.NotNull(loaded);
        var node = Assert.Single(loaded!.Steps);
        Assert.Equal(StepKinds.Trigger, node.Kind);
        Assert.Null(node.GeneralTrigger); // 旧触发器配置照旧走 Trigger 字段
        Assert.NotNull(node.Trigger);
        Assert.Equal(5, node.Trigger!.TimeoutSec);
    }

    [Fact]
    public void DisplayText_GeneralTriggerAndResponseActions_DescribeBehavior()
    {
        Assert.Contains("触发器", MakeGenTrigger().DisplayText); // 批2.5：菜单改名"插入触发器"，旧版元素触发器走"旧版"后缀
        Assert.Contains("退出循环", new StepNode { Kind = StepKinds.Break }.DisplayText);
        Assert.Contains("进入下一轮", new StepNode { Kind = StepKinds.Continue }.DisplayText);
        Assert.Contains("停止任务", new StepNode { Kind = StepKinds.StopTask }.DisplayText);
    }

    [Fact]
    public void Summary_GeneralTrigger_CombinesConditionTexts()
    {
        var g = new GeneralTriggerSpec
        {
            Logic = TriggerLogic.Or,
            Conditions =
            {
                new TriggerCondition { Source = TriggerSources.Time, IntervalMs = 5000 },
                new TriggerCondition { Source = TriggerSources.Var, Expression = "{x}", Op = ConditionOps.Greater, Threshold = "3" },
            },
        };
        var text = g.Summary();
        Assert.Contains("∨", text); // OR 连接符
        Assert.Contains("{x}", text);
    }

    // ==== Runner 执行契约（项5 信号传播） ====

    [Fact]
    public void Runner_Loop_BreakExitsEarly_LoopRoundsIsEarlyValue()
    {
        var loop = MakeLoop(5, new StepNode { Kind = StepKinds.Break });
        var runner = NewRunner(loop);
        var snap = RunToTerminal(runner);

        Assert.Equal(RecTaskRunState.Completed, snap.State); // break 不是失败
        Assert.Contains("第 1 轮 break 退出", loop.RunResult);
        Assert.Equal("1", runner.Variables["loopRounds"]); // 项11：提前退出=提前值
        Assert.Equal("5", runner.Variables["loopTarget"]); // 项11：count 模式目标=轮数
    }

    [Fact]
    public void Runner_Loop_ContinueSkipsRestOfRound()
    {
        // 每轮：setvar a → continue（跳过 setvar b）→ 两轮后 a 存在、b 不存在
        var loop = MakeLoop(2, MakeSetVar("a", "1"), new StepNode { Kind = StepKinds.Continue }, MakeSetVar("b", "1"));
        var runner = NewRunner(loop);
        var snap = RunToTerminal(runner);

        Assert.Equal(RecTaskRunState.Completed, snap.State);
        Assert.True(runner.Variables.ContainsKey("a"));
        Assert.False(runner.Variables.ContainsKey("b")); // continue 之后的子步骤被跳过
        Assert.Contains("2/2 轮", loop.RunResult);
    }

    [Fact]
    public void Runner_BreakWithoutContainer_SkipsAndContinues()
    {
        var after = MakeSetVar("x", "1");
        var runner = NewRunner(new StepNode { Kind = StepKinds.Break }, after);
        var snap = RunToTerminal(runner);

        Assert.Equal(RecTaskRunState.Completed, snap.State);
        Assert.True(runner.Variables.ContainsKey("x")); // 无外层容器=按跳过处理，后续步骤继续
    }

    [Fact]
    public void Runner_StopTask_EndsTaskAsCompleted()
    {
        var stop = new StepNode { Kind = StepKinds.StopTask };
        var after = MakeSetVar("x", "1");
        var runner = NewRunner(stop, after);
        var snap = RunToTerminal(runner);

        Assert.Equal(RecTaskRunState.Completed, snap.State); // 停止任务=按正常完成记账，不判失败
        Assert.Contains("停止任务", snap.CurrentStep);
        Assert.False(runner.Variables.ContainsKey("x")); // 后续步骤不再执行
        Assert.Contains("已发出停止任务", stop.RunResult);
    }

    [Fact]
    public void Runner_NestedLoop_BreakExitsInnerOnly()
    {
        // 外层 2 轮 × 内层 3 轮（第 1 轮即 break）：外层照常滚完 2 轮，内层每轮 break 在第 1 轮
        var inner = MakeLoop(3, new StepNode { Kind = StepKinds.Break });
        var outer = MakeLoop(2, inner);
        var runner = NewRunner(outer);
        var snap = RunToTerminal(runner);

        Assert.Equal(RecTaskRunState.Completed, snap.State);
        Assert.Contains("2/2 轮", outer.RunResult); // 外层不受内层 break 影响
        Assert.Contains("第 1 轮 break 退出", inner.RunResult);
        // 项11 后写者胜：嵌套时外层最后收尾 → 最终 {loopRounds}=外层轮次（要内层值先存自定义变量）
        Assert.Equal("2", runner.Variables["loopRounds"]);
    }

    [Fact]
    public void Runner_ParallelBranch_BreakEndsBranchOnly()
    {
        // 并行组内 break 无外层循环容器 → 只终止所在分支，其余分支照常跑完，组不失败
        var group = new StepNode { Kind = StepKinds.Parallel };
        group.Children.Add(new StepNode { Kind = StepKinds.Break });
        group.Children.Add(MakeDelay(200));
        var runner = NewRunner(group);
        var snap = RunToTerminal(runner);

        Assert.Equal(RecTaskRunState.Completed, snap.State);
        Assert.Contains("并行组完成", group.RunResult);
    }

    // ==== Runner 执行契约（项4 通用触发器） ====

    [Fact]
    public void Runner_GeneralTrigger_TimeInterval_FiresAndRunsChildren()
    {
        var child = MakeSetVar("fired", "1");
        var trig = MakeGenTrigger(g => g.Conditions.Add(
            new TriggerCondition { Source = TriggerSources.Time, TimeMode = TriggerTimeModes.Interval, IntervalMs = 200 }), child);
        var runner = NewRunner(trig);
        var snap = RunToTerminal(runner);

        Assert.Equal(RecTaskRunState.Completed, snap.State);
        Assert.True(runner.Variables.ContainsKey("fired")); // 子步骤已执行
        Assert.Contains("已触发", trig.RunResult);
    }

    [Fact]
    public void Runner_GeneralTrigger_VarCondition_FiresOnRiseEdge()
    {
        // 任务变量 x 初值 5：条件 {x} > 1 首拍即真（prevHeld=null 首拍为真算上升沿）→ 触发
        var trig = MakeGenTrigger(g => g.Conditions.Add(
            new TriggerCondition { Source = TriggerSources.Var, Expression = "{x}", Op = ConditionOps.Greater, Threshold = "1" }),
            MakeSetVar("fired", "1"));
        var runner = NewRunner(trig);
        runner.Task.Variables.Add(new TaskVariable { Name = "x", DefaultValue = "5", Type = VarTypes.Number });
        var snap = RunToTerminal(runner);

        Assert.Equal(RecTaskRunState.Completed, snap.State);
        Assert.True(runner.Variables.ContainsKey("fired"));
    }

    [Fact]
    public void Runner_GeneralTrigger_CooldownRepeatMode_TimeoutWithFireIsSuccess()
    {
        // 冷却 300ms + 间隔条件 100ms + 超时 1s：触发多次后超时——期间已触发≥1 次=成功收场（重复触发模式语义）
        var trig = MakeGenTrigger(g =>
        {
            g.TimeoutSec = 1;
            g.CooldownMs = 300;
            g.Conditions.Add(new TriggerCondition { Source = TriggerSources.Time, IntervalMs = 100 });
        });
        var runner = NewRunner(trig);
        var snap = RunToTerminal(runner);

        Assert.Equal(RecTaskRunState.Completed, snap.State);
        Assert.Contains("已触发", trig.RunResult);
        Assert.Contains("超时收场", trig.RunResult);
    }

    [Fact]
    public void Runner_GeneralTrigger_NoConditions_Fails()
    {
        var trig = MakeGenTrigger(); // 未配置任何条件=fail-closed 该步失败
        var runner = NewRunner(trig);
        var snap = RunToTerminal(runner);

        Assert.Equal(RecTaskRunState.Failed, snap.State);
        Assert.Contains("未配置任何条件", snap.LastError);
    }

    [Fact]
    public void Runner_GeneralTrigger_BreakInChild_EndsWaiting()
    {
        // 触发器子步骤 break：触发器是信号容器边界——结束等待按触发完成收场，不是失败
        var trig = MakeGenTrigger(g => g.Conditions.Add(
            new TriggerCondition { Source = TriggerSources.Time, IntervalMs = 150 }),
            new StepNode { Kind = StepKinds.Break });
        var runner = NewRunner(trig);
        var snap = RunToTerminal(runner);

        Assert.Equal(RecTaskRunState.Completed, snap.State);
        Assert.Contains("已触发", trig.RunResult);
    }
}
