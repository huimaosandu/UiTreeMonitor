// 高速循环启动确认（2026-12-25 用户需求：循环间隔 <10ms 时启动前弹窗提醒可能丢帧，用户确认才跑）。
// 判定放 Core：面板回放（StartPlayback）与主窗右键/热键启动（StartRecTask）两个入口共用一份——
// 20261224 locatedResolver 漏传实踩：入口各自实现，修复必有一处不沿共享契约落地。
using UiTreeMonitor.Core.Models;

namespace UiTreeMonitor.Core.Tasks;

public static class TaskLoopChecks
{
    /// <summary>确认阈值：循环间隔低于此值（毫秒）启动前弹窗确认（0=不补睡连拍，同样覆盖）。</summary>
    public const int FastLoopThresholdMs = 10;

    /// <summary>任务内「需要确认」的循环步骤最小间隔（递归含嵌套；仅统计间隔 &lt; 阈值的启用循环，
    /// ≥阈值或没有启用循环返回 null = 调用方无需弹窗）。阈值判定单源在此，调用方不得自行再判。</summary>
    public static int? FastestLoopIntervalMs(RecordingTask task)
    {
        int? min = null;
        Walk(task.Steps, ref min);
        return min;
    }

    private static void Walk(List<StepNode> steps, ref int? min)
    {
        foreach (var s in steps)
        {
            if (!s.IsEnabled) continue;
            if (s.Kind == StepKinds.Loop && s.LoopIntervalMs < FastLoopThresholdMs
                && (min is null || s.LoopIntervalMs < min))
                min = s.LoopIntervalMs;
            if (s.Children.Count > 0) Walk(s.Children, ref min);
        }
    }
}
