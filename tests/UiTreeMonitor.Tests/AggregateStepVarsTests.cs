// 20261228 聚合步骤变量（用户定口径："默认不特意选择步骤"的右侧变量=聚合三件套）：
// · {ok}=前面已执行步骤全部成功才为 True（截图步骤以保存完成为准——保存未确认 fail-closed，保存失败=False）
// · {startTime}=第一步骤开始时刻 / {endTime}=上一步骤（最近完成步骤）结束时刻
// · 第一步骤执行前引用=fail-closed；引用名大小写不敏感（与 _vars 口径一致）
// · StepVarCatalog：聚合条目 StepPos=""（不进"步骤"下拉——不属于任何一步，只做默认态列表）
using System;
using System.Collections.Generic;
using UiTreeMonitor.Core.Models;
using UiTreeMonitor.Core.Tasks;
using Xunit;

public class AggregateStepVarsTests
{
    private static StepNode MakeSetVar(string name, string value) => new() { Kind = StepKinds.SetVar, VarName = name, VarValue = value };

    private static StepNode MakeDelay(int ms) => new() { Kind = StepKinds.Delay, DelayMs = ms };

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
        new RecordingTask { Name = "聚合变量回归", Steps = new List<StepNode>(steps) }, _ => null);

    [Fact]
    public void Runner_Aggregates_Ok_StartTime_EndTime_Substituted()
    {
        // 1) 延时（造出"前面已执行步骤"，且与引用步之间拉开真实时刻差）→ 2) 引用聚合三件套
        var runner = NewRunner(MakeDelay(30), MakeSetVar("agg", "{ok}|{startTime}|{endTime}"));
        var snap = RunToTerminal(runner);

        Assert.Equal(RecTaskRunState.Completed, snap.State);
        Assert.Matches(@"^True\|\d{2}:\d{2}:\d{2}\|\d{2}:\d{2}:\d{2}$", runner.Variables["agg"]);
    }

    [Fact]
    public void Runner_Aggregate_CaseInsensitive()
    {
        var runner = NewRunner(MakeSetVar("a", "x"), MakeSetVar("agg", "{OK}"));
        RunToTerminal(runner);

        Assert.Equal("True", runner.Variables["agg"]); // 与 _vars OrdinalIgnoreCase 同口径
    }

    [Fact]
    public void Runner_Aggregate_BeforeAnyStep_FailsClosed()
    {
        // 第一步骤自己引用聚合：前面没有任何已执行完步骤 → fail-closed（不静默空串/True）
        var runner = NewRunner(MakeSetVar("agg", "{ok}"));
        var snap = RunToTerminal(runner);

        Assert.Equal(RecTaskRunState.Failed, snap.State);
        Assert.Contains("尚无已执行完的步骤", snap.LastError);
    }

    [Fact]
    public void Runner_Aggregate_StartTime_IsFirstStep_EndTime_IsLastStep()
    {
        // 首步延时 1200ms（HH:mm:ss 秒级截断：两端各丢 ≤999ms，解析差下界=1200-999-999≈200ms）
        var runner = NewRunner(MakeDelay(1200), MakeSetVar("span", "{startTime}~{endTime}"));
        RunToTerminal(runner);

        var parts = runner.Variables["span"].Split('~');
        var start = DateTime.ParseExact(parts[0], "HH:mm:ss", null);
        var end = DateTime.ParseExact(parts[1], "HH:mm:ss", null);
        Assert.True((end - start).TotalMilliseconds >= 200, $"span too small: {parts[0]}~{parts[1]}");
    }

    [Fact]
    public void Catalog_Aggregates_StepPosEmpty_NotAStepEntry()
    {
        var steps = new List<StepNode> { MakeDelay(1) };
        var cat = StepVarCatalog.Build(steps, stopAt: null);

        foreach (var (insert, label, kind) in new[]
        {
            ("{ok}", "ok", StepVarKind.Bool),
            ("{startTime}", "startTime", StepVarKind.Time),
            ("{endTime}", "endTime", StepVarKind.Time),
        })
        {
            var e = Assert.Single(cat, x => x.Insert == insert);
            Assert.Equal("", e.StepPos); // 不属于任何一步：步骤下拉（按 StepPos 分组）不得列出
            Assert.Equal(label, e.VarLabel);
            Assert.Equal(kind, e.Kind);
        }
    }

    [Fact]
    public void Catalog_AggregatePattern_MatchesThreeNames_Only()
    {
        Assert.True(TaskExpression.AggregateVarPattern.IsMatch("{ok}"));
        Assert.True(TaskExpression.AggregateVarPattern.IsMatch("{StartTime}"));
        Assert.True(TaskExpression.AggregateVarPattern.IsMatch("{ENDTIME}"));
        Assert.False(TaskExpression.AggregateVarPattern.IsMatch("{oks}"));      // 非保留名=普通变量通道
        Assert.False(TaskExpression.AggregateVarPattern.IsMatch("{1.Ok}"));     // 步骤寻址不抢
        Assert.Matches("ok", TaskExpression.AggregateVarPattern.Match("{Ok}").Groups[1].Value.ToLowerInvariant());
    }
}
