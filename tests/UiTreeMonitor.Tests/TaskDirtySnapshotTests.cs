// 任务"（未保存）"脏检查快照回归（20261230：内容变→快照变；元数据无关→快照稳定）
using UiTreeMonitor.Core.Models;
using Xunit;

namespace UiTreeMonitor.Tests;

public class TaskDirtySnapshotTests
{
    private static TaskVariable Var(string name, string val) => new() { Name = name, DefaultValue = val };

    [Fact]
    public void Snapshot_Stable_WhenNothingChanged()
    {
        var vars = new List<TaskVariable> { Var("a", "1") };
        var steps = new List<StepNode> { new() { Kind = StepKinds.Delay } };
        var s1 = RecordingTask.SnapshotForDirtyCheck("任务A", vars, steps);
        var s2 = RecordingTask.SnapshotForDirtyCheck("任务A", vars, steps);
        Assert.Equal(s1, s2);
    }

    [Fact]
    public void Snapshot_Detects_StepMutation()
    {
        var steps = new List<StepNode> { new() { Kind = StepKinds.Delay, LoopCount = 1 } };
        var before = RecordingTask.SnapshotForDirtyCheck("t", new List<TaskVariable>(), steps);
        steps[0].LoopCount = 3; // 原位改（面板编辑即此形态）
        var after = RecordingTask.SnapshotForDirtyCheck("t", new List<TaskVariable>(), steps);
        Assert.NotEqual(before, after);
    }

    [Fact]
    public void Snapshot_Detects_Name_And_Variable_Change()
    {
        var steps = new List<StepNode> { new() };
        var vars = new List<TaskVariable>();
        var before = RecordingTask.SnapshotForDirtyCheck("旧名", vars, steps);
        Assert.NotEqual(before, RecordingTask.SnapshotForDirtyCheck("新名", vars, steps)); // 改名=内容变
        vars.Add(Var("v", "x"));
        Assert.NotEqual(before, RecordingTask.SnapshotForDirtyCheck("旧名", vars, steps)); // 变量表编辑=内容变
    }

    [Fact]
    public void Snapshot_ListLevelInsert_IsVisible()
    {
        var steps = new List<StepNode> { new() };
        var before = RecordingTask.SnapshotForDirtyCheck("t", new List<TaskVariable>(), steps);
        steps.Insert(0, new StepNode()); // 列表级插步（面板插入动作即此形态）
        var after = RecordingTask.SnapshotForDirtyCheck("t", new List<TaskVariable>(), steps);
        Assert.NotEqual(before, after);
    }
}
