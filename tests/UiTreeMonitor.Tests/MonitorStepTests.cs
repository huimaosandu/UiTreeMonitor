using System;
using System.Collections.Generic;
using System.Threading;
using UiTreeMonitor.Core.Models;
using UiTreeMonitor.Core.Tasks;
using Xunit;

/// <summary>监控采样步骤（工单②"监控并入录制回放"）：模型契约 + Runner 执行契约。
/// 步骤=单点原子步骤（采样循环在回放端注册的真实监控任务内部，不展开为循环体）。</summary>
public class MonitorStepTests
{
    private const string Spec = "spec:v3|route=structure|proc=testapp|rid=42|name=深度|type=Edit";

    private static MonitorStepSpec MakeMonitor() => new()
    {
        ElementSpec = Spec,
        ElementName = "深度 Edit",
        Property = "ValuePattern.Value",
        IntervalMs = 500,
        DurationSec = 60,
        Extractors = new List<string> { @"re:(\d+\.?\d*)" },
        TaskName = "回放-深度 Edit-ValuePattern-Value",
        LiveRead = true,
        SyncScreenshotEveryN = 5,
        SyncScreenshotDir = @"E:\shots",
        SyncScreenshotElementAutomationId = "QApplication.TestPanel.QWidget.QGroupBox.QLineEdit",
    };

    private static StepNode MakeNode() => new()
    {
        Kind = StepKinds.Monitor,
        Route = StepRoutes.FromSpec(Spec),
        Monitor = MakeMonitor(),
    };

    // ==== 模型契约 ====

    [Fact]
    public void Clone_Monitor_FullFieldDeepCopy()
    {
        var node = MakeNode();
        var copy = node.Clone();

        var m = copy.Monitor!;
        Assert.NotSame(node.Monitor, m);
        Assert.Equal(Spec, m.ElementSpec);
        Assert.Equal("深度 Edit", m.ElementName);
        Assert.Equal("ValuePattern.Value", m.Property);
        Assert.Equal(500, m.IntervalMs);
        Assert.Equal(60, m.DurationSec);
        Assert.Equal(new List<string> { @"re:(\d+\.?\d*)" }, m.Extractors);
        Assert.Equal("回放-深度 Edit-ValuePattern-Value", m.TaskName);
        Assert.Equal(StepKinds.Monitor, copy.Kind);
        Assert.Equal(Routes.Structure, copy.Route);
        // 直读路线 + 同步截图槽（方案二：新字段漏 Clone = 配置静默丢失）
        Assert.True(m.LiveRead);
        Assert.Equal(5, m.SyncScreenshotEveryN);
        Assert.Equal(@"E:\shots", m.SyncScreenshotDir);
        Assert.Equal("QApplication.TestPanel.QWidget.QGroupBox.QLineEdit", m.SyncScreenshotElementAutomationId);
    }

    [Fact]
    public void JsonRoundTrip_Monitor_PreservesAllFields()
    {
        // 保存任务 = ToJson 落盘 → FromJson 加载：监控配置丢字段=用户配置静默丢失
        var task = new RecordingTask { Name = "含监控步骤的任务", Steps = new List<StepNode> { MakeNode() } };
        var loaded = RecordingTask.FromJson(task.ToJson());

        Assert.NotNull(loaded);
        var node = Assert.Single(loaded!.Steps);
        var m = node.Monitor;
        Assert.NotNull(m);
        Assert.Equal(Spec, m!.ElementSpec);
        Assert.Equal("ValuePattern.Value", m.Property);
        Assert.Equal(500, m.IntervalMs);
        Assert.Equal(60, m.DurationSec);
        Assert.Single(m.Extractors);
        Assert.Equal(StepKinds.Monitor, node.Kind);
        // 新字段进 JSON（camelCase 往返）——丢了=保存任务即丢直读/同步截图配置
        Assert.True(m!.LiveRead);
        Assert.Equal(5, m.SyncScreenshotEveryN);
        Assert.Equal(@"E:\shots", m.SyncScreenshotDir);
    }

    [Fact]
    public void DisplayText_Monitor_DescribesTargetAndCadence()
    {
        Assert.Contains("📡 监控采样", MakeNode().DisplayText);
        Assert.Contains("ValuePattern.Value", MakeNode().DisplayText);
        Assert.Contains("1min", MakeNode().DisplayText); // FormatDuration(60_000)

        var unconfigured = new StepNode { Kind = StepKinds.Monitor };
        Assert.Contains("未配置", unconfigured.DisplayText);
    }

    // ==== Runner 执行契约（fail-closed 三连 + fake 通道端到端） ====

    /// <summary>同步等待回放到终态（Runner 跑在后台 STA 线程）。</summary>
    private static TaskRunSnapshot RunToTerminal(RecordingTaskRunner runner)
    {
        var deadline = DateTime.Now.AddSeconds(10);
        runner.Start();
        while (runner.Snapshot.State is RecTaskRunState.Pending or RecTaskRunState.Running
               or RecTaskRunState.WaitingTrigger or RecTaskRunState.WaitingTimer)
        {
            if (DateTime.Now > deadline) throw new TimeoutException("回放 10 秒未到终态");
            Thread.Sleep(20);
        }
        return runner.Snapshot;
    }

    [Fact]
    public void Runner_Monitor_NoExecutor_FailsClosed()
    {
        var runner = new RecordingTaskRunner(
            new RecordingTask { Name = "无通道", Steps = new List<StepNode> { MakeNode() } },
            _ => null);
        var snap = RunToTerminal(runner);

        Assert.Equal(RecTaskRunState.Failed, snap.State);
        Assert.Contains("无监控调度通道", snap.LastError);
    }

    [Fact]
    public void Runner_Monitor_ZeroDuration_FailsClosed()
    {
        var node = MakeNode();
        node.Monitor!.DurationSec = 0; // 回放不允许无限期占用
        var runner = new RecordingTaskRunner(
            new RecordingTask { Name = "零时长", Steps = new List<StepNode> { node } },
            _ => null,
            null,
            (_, _) => "不应被调用");
        var snap = RunToTerminal(runner);

        Assert.Equal(RecTaskRunState.Failed, snap.State);
        Assert.Contains("时长必须大于 0", snap.LastError);
    }

    [Fact]
    public void Runner_Monitor_Unconfigured_FailsClosed()
    {
        var node = new StepNode { Kind = StepKinds.Monitor }; // Monitor 为 null
        var runner = new RecordingTaskRunner(
            new RecordingTask { Name = "未配置", Steps = new List<StepNode> { node } },
            _ => null,
            null,
            (_, _) => "不应被调用");
        var snap = RunToTerminal(runner);

        Assert.Equal(RecTaskRunState.Failed, snap.State);
        Assert.Contains("未配置目标元素", snap.LastError);
    }

    [Fact]
    public void Runner_Monitor_ExecutorReceivesStepAndSummaryBecomesLastVar()
    {
        MonitorStepSpec? received = null;
        var node = MakeNode();
        var runner = new RecordingTaskRunner(
            new RecordingTask { Name = "fake通道", Steps = new List<StepNode> { node } },
            _ => null,
            null,
            (m, ct) =>
            {
                received = m;
                Assert.False(ct.IsCancellationRequested);
                return $"监控采样完成 [{m.TaskName}]：共 120 点";
            });
        var snap = RunToTerminal(runner);

        Assert.Equal(RecTaskRunState.Completed, snap.State);
        Assert.NotNull(received);
        Assert.Equal("ValuePattern.Value", received!.Property);
        Assert.Equal(500, received.IntervalMs);
        Assert.Equal("监控采样完成 [回放-深度 Edit-ValuePattern-Value]：共 120 点", runner.Variables["last"]);
        Assert.Equal("True", runner.Variables["lastOk"]); // lastOk 以 bool.ToString() 落变量（既有惯例）
    }
}
