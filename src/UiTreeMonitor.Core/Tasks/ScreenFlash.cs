// 截图步骤的用户交互感知（2026-12-19 收口）：高亮框本体是 WPF 窗口（App 注入回调，回放线程没有消息泵），
// 这里只保留节奏参数。捕获改走窗口内容离屏路线（ScreenCapture.CaptureWindow，遮挡/非前台也能拍到目标本身），
// 原置前逻辑（SetForegroundWindow）对正确性不再必要，已删除。
using System;

namespace UiTreeMonitor.Core.Tasks;

internal static class ScreenFlash
{
    /// <summary>高亮框默认停留时长：短了看不见、长了拖慢任务，1.5s 实测可感知。</summary>
    public const int FlashMs = 1500;
}
