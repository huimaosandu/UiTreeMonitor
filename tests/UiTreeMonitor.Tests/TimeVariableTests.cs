// 20261231 时间类型变量（用户需求）：声明 Type=time + TimeFormat（默认 YYYY-MM-DD hh:mm:ss.SSS），
// 引用 {时间变量} 的步骤在运行期取此刻当前时间并按格式输出；时间变量不可被步骤写入。
using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using System.Threading;
using UiTreeMonitor.Core.Models;
using UiTreeMonitor.Core.Tasks;
using Xunit;

namespace UiTreeMonitor.Tests;

public class TimeVariableTests
{
    [Fact]
    public void FormatTime_DefaultFormat_IsFullTimestampWithMillis()
    {
        var t = new DateTime(2026, 12, 31, 16, 5, 9, 123);
        var text = VarTypes.FormatTime(t, VarTypes.DefaultTimeFormat);
        Assert.Equal("2026-12-31 16:05:09.123", text);
        Assert.Equal("YYYY-MM-DD hh:mm:ss.SSS", VarTypes.DefaultTimeFormat);
        Assert.Equal("时间", VarTypes.DisplayName(VarTypes.Time));
        Assert.Null(VarTypes.ValidateTimeFormat(VarTypes.DefaultTimeFormat));
        Assert.NotNull(VarTypes.ValidateTimeFormat("   "));
    }

    [Fact]
    public void FormatTime_CustomFormats_Work()
    {
        var t = new DateTime(2026, 3, 7, 8, 9, 5, 42);
        Assert.Equal("2026/03/07 08:09:05", VarTypes.FormatTime(t, "YYYY/MM/DD hh:mm:ss"));
        Assert.Equal("2026-03-07 08:09:05.042", VarTypes.FormatTime(t, "yyyy-MM-dd HH:mm:ss.fff"));
        Assert.Equal("26-3-7 8:9:5", VarTypes.FormatTime(t, "YY-M-D h:m:s"));
        Assert.Equal("literal", VarTypes.FormatTime(t, "literal"));
    }

    [Fact]
    public void TaskVariable_TimeFormat_JsonRoundTrip()
    {
        var task = new RecordingTask
        {
            Name = "时间变量往返",
            Variables =
            {
                new TaskVariable { Name = "t", Type = VarTypes.Time, TimeFormat = "YYYY/MM/DD hh:mm:ss" },
            },
        };
        var back = RecordingTask.FromJson(task.ToJson());
        Assert.NotNull(back);
        var v = Assert.Single(back!.Variables);
        Assert.Equal(VarTypes.Time, v.Type);
        Assert.Equal("YYYY/MM/DD hh:mm:ss", v.TimeFormat);
    }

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

    [Fact]
    public void Runner_TimeVariable_ReferenceGetsCurrentRuntimeTime()
    {
        var before = DateTime.Now;
        var task = new RecordingTask
        {
            Name = "时间变量引用",
            Variables =
            {
                new TaskVariable { Name = "nowTime", Type = VarTypes.Time },
            },
            Steps =
            {
                new StepNode { Kind = StepKinds.SetVar, VarName = "out", VarValue = "{nowTime}" },
            },
        };
        var (runner, done) = RunTask(task);
        using var _ = runner;
        Assert.True(done.Wait(TimeSpan.FromSeconds(15)), "任务未在 15s 内结束");
        var after = DateTime.Now;

        Assert.Equal(RecTaskRunState.Completed, runner.Snapshot.State);
        var text = runner.Variables["out"];
        Assert.Matches(new Regex(@"^\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}\.\d{3}$"), text);
        var parsed = DateTime.ParseExact(text, "yyyy-MM-dd HH:mm:ss.fff", null);
        Assert.InRange(parsed, before.AddSeconds(-1), after.AddMilliseconds(50));
    }

    [Fact]
    public void TaskVarEntries_TimeVariable_AvailableEvenWithNoPriorSteps()
    {
        var vars = new[]
        {
            new TaskVariable { Name = "TM", Type = VarTypes.Time, TimeFormat = "YYYY-MM-DD hh:mm:ss.SSS" },
            new TaskVariable { Name = "n", Type = VarTypes.Number, DefaultValue = "3" },
        };
        var entries = StepVarCatalog.TaskVarEntries(vars);
        Assert.Contains(entries, e => e.Insert == "{TM}" && e.VarLabel == "TM" && e.Kind == StepVarKind.Time);
        Assert.Contains(entries, e => e.Insert == "{n}" && e.Kind == StepVarKind.Number);
        Assert.Contains(entries, e => e.VarLabel == "TM" && e.Desc.Contains("YYYY-MM-DD hh:mm:ss.SSS"));
        // 第一步（无前置步骤）的步骤产出目录为空，但任务变量条目仍可独立提供
        Assert.Empty(StepVarCatalog.Build(new List<StepNode>(), stopAt: null).Where(e => e.StepPos.Length > 0));
    }

    [Fact]
    public void Runner_TimeVariable_CustomFormatAndWriteRejected()
    {
        var task = new RecordingTask
        {
            Name = "时间变量自定义格式",
            Variables =
            {
                new TaskVariable { Name = "t", Type = VarTypes.Time, TimeFormat = "hh:mm:ss" },
            },
            Steps =
            {
                new StepNode { Kind = StepKinds.SetVar, VarName = "out", VarValue = "{t}" },
            },
        };
        var (runner, done) = RunTask(task);
        using var _ = runner;
        Assert.True(done.Wait(TimeSpan.FromSeconds(15)), "任务未在 15s 内结束");
        Assert.Matches(new Regex(@"^\d{2}:\d{2}:\d{2}$"), runner.Variables["out"]);

        // 时间变量是运行期时钟：步骤写入 fail-closed（不静默写入一个随后被时钟覆盖的值）
        var bad = new RecordingTask
        {
            Name = "时间变量禁止写入",
            Variables = { new TaskVariable { Name = "t", Type = VarTypes.Time } },
            Steps = { new StepNode { Kind = StepKinds.SetVar, VarName = "t", VarValue = "x" } },
        };
        var (runner2, done2) = RunTask(bad);
        using var _2 = runner2;
        Assert.True(done2.Wait(TimeSpan.FromSeconds(15)), "任务未在 15s 内结束");
        Assert.Equal(RecTaskRunState.Failed, runner2.Snapshot.State);
        Assert.Contains("时间类型", runner2.Snapshot.LastError);
    }
}
