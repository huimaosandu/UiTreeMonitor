// 回放的 UI 交互通道：App 注入实现（主线程 Dispatcher 上执行），Core 只定义契约
using System;
using UiTreeMonitor.Core.Models;

namespace UiTreeMonitor.Core.Tasks;

/// <summary>弹窗步骤的用户应答：Confirmed=是/确定；Input=文本/数值输入；Cancelled=用户取消（该步骤失败）。</summary>
public sealed record PromptAnswer(bool Confirmed, string? Input, bool Cancelled = false)
{
    /// <summary>用户点了取消/关闭弹窗（运行器语义：步骤失败，任务中止）。</summary>
    public static PromptAnswer Cancel() => new(false, null, Cancelled: true);
}

/// <summary>回放/录制任务的 UI 交互回调集（回放 STA 线程触发；实现方负责调度到 UI 线程）。
/// · ScreenHighlight：截图步骤的屏幕高亮框（on=false 关闭）。
/// · Notify：通知步骤的 Windows 弹窗通知（发后即忘，不阻塞回放）。
/// · Prompt：弹窗步骤的模态交互（同步阻塞回放线程直至用户应答；null 通道=该步骤失败）。</summary>
public sealed class PlaybackUi
{
    public Action<System.Drawing.Rectangle, bool>? ScreenHighlight { get; init; }
    public Action<string, string, int, string>? Notify { get; init; }   // (标题, 正文, 自动关闭秒数 0=常驻直到点击, 级别=NotifyLevels)
    public Func<StepNode, PromptAnswer>? Prompt { get; init; }  // 入参=步骤配置，出参=用户应答
}
