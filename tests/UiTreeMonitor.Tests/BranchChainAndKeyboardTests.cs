// 20261230 三项功能回归：条件步骤 if/elseif/else 链 + 通知四级 + 键盘触发（解析/规范/摘要）
using System.Threading;
using UiTreeMonitor.Core.Models;
using UiTreeMonitor.Core.Tasks;
using Xunit;

namespace UiTreeMonitor.Tests;

public class BranchChainAndKeyboardTests
{
    /// <summary>端到端跑一个任务并等待结束（15s 超时=测试挂起，直接失败）。</summary>
    private static (RecordingTaskRunner Runner, ManualResetEventSlim Done) RunTask(RecordingTask task)
    {
        var done = new ManualResetEventSlim();
        var runner = new RecordingTaskRunner(task, _ => null);
        runner.StateChanged += s =>
        {
            if (s.State is RecTaskRunState.Completed or RecTaskRunState.Failed or RecTaskRunState.Cancelled)
                done.Set();
        };
        runner.Start();
        return (runner, done);
    }

    private static void WaitDone(ManualResetEventSlim done, RecordingTaskRunner runner)
    {
        Assert.True(done.Wait(TimeSpan.FromSeconds(15)), "任务未在 15s 内结束");
    }

    private static StepNode Cond(string role, string left, string op, string right, string outVar, string outVal) => new()
    {
        Kind = StepKinds.Condition,
        CondRole = role,
        ConditionLeft = left, ConditionOp = op, ConditionRight = right,
        Children = { new StepNode { Kind = StepKinds.SetVar, VarName = outVar, VarValue = outVal } },
    };

    private static RecordingTask ChainTask(string idxVal) => new()
    {
        Name = "分支链测试",
        Steps =
        {
            new StepNode { Kind = StepKinds.SetVar, VarName = "idx", VarValue = idxVal },
            Cond(CondRoles.If, "{idx}", ConditionOps.GreaterOrEqual, "5", "out", "if分支"),
            Cond(CondRoles.ElseIf, "{idx}", ConditionOps.GreaterOrEqual, "3", "out", "elseif1分支"),
            Cond(CondRoles.ElseIf, "{idx}", ConditionOps.Equal, "2", "out", "elseif2分支"),
            Cond(CondRoles.Else, "", ConditionOps.Equal, "", "out", "else分支"),
        },
    };

    [Fact]
    public void Branch_Chain_HitsIf_SkipsOthers()
    {
        var task = ChainTask("5");
        var (runner, done) = RunTask(task);
        using var _ = runner;
        WaitDone(done, runner);
        Assert.Equal(RecTaskRunState.Completed, runner.Snapshot.State);
        Assert.Equal("if分支", runner.Variables["out"]);
        // 链内其余节点记账"已随链跳过"（不静默——用户看得到它们为什么没跑）
        Assert.Contains("已随 if 链跳过", task.Steps[2].RunResult);
        Assert.Contains("已随 if 链跳过", task.Steps[4].RunResult);
        Assert.Contains("满足，子步骤 1 个已执行", task.Steps[1].RunResult);
    }

    [Fact]
    public void Branch_Chain_HitsSecondElseIf()
    {
        var task = ChainTask("2");
        var (runner, done) = RunTask(task);
        using var _ = runner;
        WaitDone(done, runner);
        Assert.Equal(RecTaskRunState.Completed, runner.Snapshot.State);
        Assert.Equal("elseif2分支", runner.Variables["out"]);
        Assert.Contains("不满足", task.Steps[1].RunResult);
        Assert.Contains("满足，子步骤 1 个已执行", task.Steps[3].RunResult);
        Assert.Contains("已随 if 链跳过", task.Steps[4].RunResult); // else 兜底未启用
    }

    [Fact]
    public void Branch_Chain_FallsToElse()
    {
        var task = ChainTask("0");
        var (runner, done) = RunTask(task);
        using var _ = runner;
        WaitDone(done, runner);
        Assert.Equal(RecTaskRunState.Completed, runner.Snapshot.State);
        Assert.Equal("else分支", runner.Variables["out"]);
        Assert.Contains("兜底）命中", task.Steps[4].RunResult);
    }

    [Fact]
    public void Branch_BareElse_FailClosed()
    {
        // 裸 else（无前导 if，如被单独运行/删除链头）= 任务失败并带可定位原因，不静默跳过
        var task = new RecordingTask
        {
            Name = "裸else测试",
            Steps = { Cond(CondRoles.Else, "", ConditionOps.Equal, "", "out", "不该执行") },
        };
        var (runner, done) = RunTask(task);
        using var _ = runner;
        WaitDone(done, runner);
        Assert.Equal(RecTaskRunState.Failed, runner.Snapshot.State);
        Assert.Contains("必须跟在条件判断", task.Steps[0].RunResult);
        Assert.False(runner.Variables.ContainsKey("out"));
    }

    [Fact]
    public void Branch_NextIf_EndsChain()
    {
        // 两条相邻链互不越界：第二条链的 if 自行求值（第一条链的 else 不会吞掉它）
        var task = new RecordingTask
        {
            Name = "相邻链测试",
            Steps =
            {
                new StepNode { Kind = StepKinds.SetVar, VarName = "idx", VarValue = "0" },
                Cond(CondRoles.If, "{idx}", ConditionOps.GreaterOrEqual, "5", "out1", "A"),
                Cond(CondRoles.Else, "", ConditionOps.Equal, "", "out1", "B"),
                Cond(CondRoles.If, "{idx}", ConditionOps.Less, "5", "out2", "C"),
            },
        };
        var (runner, done) = RunTask(task);
        using var _ = runner;
        WaitDone(done, runner);
        Assert.Equal(RecTaskRunState.Completed, runner.Snapshot.State);
        Assert.Equal("B", runner.Variables["out1"]); // 第一条链走 else
        Assert.Equal("C", runner.Variables["out2"]); // 第二条链的 if 正常求值
    }

    [Fact]
    public void Parallel_RejectsChainBranch()
    {
        // 并行组直接子级混入 elseif = 配置非法（链语义依赖串行顺序）→ fail-closed
        var task = new RecordingTask
        {
            Name = "并行拒绝分支测试",
            Variables = { new TaskVariable { Name = "p", DefaultValue = "x" } },
            Steps =
            {
                new StepNode
                {
                    Kind = StepKinds.Parallel,
                    Children =
                    {
                        Cond(CondRoles.If, "{p}", ConditionOps.Equal, "x", "a", "1"),
                        Cond(CondRoles.ElseIf, "{p}", ConditionOps.Equal, "y", "b", "2"),
                    },
                },
            },
        };
        var (runner, done) = RunTask(task);
        using var _ = runner;
        WaitDone(done, runner);
        Assert.Equal(RecTaskRunState.Failed, runner.Snapshot.State);
        Assert.Contains("并行组内不支持", task.Steps[0].RunResult);
    }

    [Fact]
    public void OldTask_Json_Defaults_ToIfAndInfoLevel()
    {
        // 旧任务 JSON 无 condRole/notifyLevel 字段 → 默认 if / info（行为零变化）；显式值随 JSON 往返保留
        var task = new RecordingTask
        {
            Name = "兼容测试",
            Steps =
            {
                new StepNode { Kind = StepKinds.Condition, ConditionLeft = "1", ConditionRight = "1" },
                new StepNode { Kind = StepKinds.Notification, NotifyLevel = NotifyLevels.Fail, NotifyText = "出错了" },
            },
        };
        Assert.Equal(CondRoles.If, task.Steps[0].CondRole);
        Assert.Equal(NotifyLevels.Info, new StepNode().NotifyLevel);

        var back = RecordingTask.FromJson(task.ToJson());
        Assert.NotNull(back);
        Assert.Equal(CondRoles.If, back.Steps[0].CondRole);         // 缺省字段落默认
        Assert.Equal(NotifyLevels.Fail, back.Steps[1].NotifyLevel); // 显式值往返保留
        Assert.Equal(NotifyLevels.Info, new StepNode().NotifyLevel);
    }

    [Fact]
    public void Clone_Preserves_CondRole_NotifyLevel_KeyCombo()
    {
        var node = new StepNode
        {
            Kind = StepKinds.Condition, CondRole = CondRoles.ElseIf,
            ConditionLeft = "{a}", ConditionOp = ConditionOps.Equal, ConditionRight = "1",
        };
        var notify = new StepNode { Kind = StepKinds.Notification, NotifyLevel = NotifyLevels.Warn };
        var trigger = new StepNode
        {
            Kind = StepKinds.Trigger,
            GeneralTrigger = new GeneralTriggerSpec
            {
                Conditions = { new TriggerCondition { Source = TriggerSources.Key, KeyCombo = "Ctrl+Shift+1" } },
            },
        };
        Assert.Equal(CondRoles.ElseIf, node.Clone().CondRole);
        Assert.Equal(NotifyLevels.Warn, notify.Clone().NotifyLevel);
        var clonedCond = trigger.Clone().GeneralTrigger!.Conditions[0];
        Assert.Equal(TriggerSources.Key, clonedCond.Source);
        Assert.Equal("Ctrl+Shift+1", clonedCond.KeyCombo);
    }

    [Fact]
    public void NotifyLevel_DisplayText_Mark()
    {
        var ok = new StepNode { Kind = StepKinds.Notification, NotifyLevel = NotifyLevels.Success, NotifyText = "采集完成" };
        var info = new StepNode { Kind = StepKinds.Notification, NotifyText = "进度" };
        Assert.Contains("【成功】", ok.DisplayText);
        Assert.DoesNotContain("【", info.DisplayText); // 信息=无角标（旧任务显示零变化）
    }

    [Fact]
    public void KeyboardHotkey_Parse_Normalize_Validate()
    {
        Assert.Null(KeyboardHotkey.Validate("Ctrl+Shift+1"));
        Assert.Null(KeyboardHotkey.Validate("F5"));
        Assert.Null(KeyboardHotkey.Validate("Ctrl+A"));
        Assert.NotNull(KeyboardHotkey.Validate(""));                 // 空
        Assert.NotNull(KeyboardHotkey.Validate("Ctrl+Shift+"));      // 只有修饰键
        Assert.NotNull(KeyboardHotkey.Validate("Ctrl+京"));           // 不可识别主键
        Assert.NotNull(KeyboardHotkey.Validate("F1+5"));             // 主键放最后：F1 不是修饰键
        // 规范化：修饰键固定序 + 大小写归一
        Assert.Equal("Ctrl+Shift+1", KeyboardHotkey.Normalize("shift+CTRL+1"));
        Assert.Equal("Ctrl+Alt+F5", KeyboardHotkey.Normalize("F5+ctrl+alt"));
        Assert.Equal("1", KeyboardHotkey.Normalize("1")); // 纯主键也合法（无修饰键）
        Assert.Equal("Ctrl+Num5", KeyboardHotkey.Normalize("num5+Ctrl"));
    }

    [Fact]
    public void KeyboardHotkey_IsDown_FalseWhenIdle()
    {
        // 测试进程无键按下 → 组合不成立（此断言只在无人按 Ctrl+Shift+1 时成立；实机验证时注意）
        Assert.False(KeyboardHotkey.IsDown("Ctrl+Shift+1"));
        Assert.False(KeyboardHotkey.IsDown("不合法")); // 解析失败=未按下（不抛）
    }

    [Fact]
    public void TriggerCondition_Key_Summary()
    {
        var c = new TriggerCondition { Source = TriggerSources.Key, KeyCombo = "Ctrl+Shift+1" };
        Assert.Equal("⌨ Ctrl+Shift+1", c.Summary());
    }
}
