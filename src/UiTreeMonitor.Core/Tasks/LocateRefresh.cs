// 定位缓存的周期全校验间隔（梯度，2026-12-23 与用户拍板）：
// rid 快校验只能证明"缓存元素还活着且还是那个实例"，证明不了"它还在 spec 路径那个位置"——
// 位置漂移只能靠全量 path+sig 重新定位发现，但全量校验不必每拍做（独立线程按梯度间隔兜底）。
// 梯度规则（用户举例 5min~1h 用时长/20、>1h 用时长/50 的连续化改进版）：
//   预期时长 <5min        → 不做周期全校验（短任务 UI 重排风险窗口小；快校验+死元素当拍发现已够）
//   ≥5min                → interval = clamp(时长/50, 下限 15s, 上限 min(30min, 时长/20))
// 1h 边界连续单调（恰好 72s，不会从 3min 跳到 1.2min）；永不慢于 时长/20、快于 时长/50。
// 未知时长（无 loop / 手动停止）按 1h 档（72s）。
using System;

namespace UiTreeMonitor.Core.Tasks;

public static class LocateRefresh
{
    /// <summary>按任务预期时长算周期全校验间隔；null=不做周期全校验（短任务）。</summary>
    public static TimeSpan? IntervalFor(TimeSpan expected)
    {
        if (expected == TimeSpan.Zero) expected = TimeSpan.FromHours(1); // 未知时长 → 1h 档
        if (expected < TimeSpan.FromMinutes(5)) return null;

        var floor = TimeSpan.FromSeconds(15);
        var cap = TimeSpan.FromTicks(Math.Min(TimeSpan.FromMinutes(30).Ticks, expected.Ticks / 20));
        var interval = TimeSpan.FromTicks(expected.Ticks / 50);
        if (interval < floor) interval = floor;
        if (interval > cap) interval = cap;
        return interval;
    }
}
