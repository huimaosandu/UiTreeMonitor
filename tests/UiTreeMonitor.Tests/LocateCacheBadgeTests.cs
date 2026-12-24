// 定位缓存 B 方案（rid 快校验 + 梯度周期全校验，2026-12-23）回归：
// ① 梯度间隔纯函数 · ② 徽章活性语义 · ③ Runner 读路径缓存行为（活徽章/死徽章/无徽章）
using System;
using System.Collections.Generic;
using Axe.Windows.Core.Bases;
using UiTreeMonitor.Core.Models;
using UiTreeMonitor.Core.Tasks;
using UiTreeMonitor.Core.Uia;
using Xunit;

public class LocateCacheBadgeTests
{
    private const string Spec = "spec:v3|route=structure|proc=testapp|rid=42|name=深度|type=Edit";

    // ==== ① 梯度间隔：interval = clamp(时长/50, 15s, min(30min, 时长/20))；<5min 不校验；未知=1h 档 ====

    [Theory]
    [InlineData("00:00:08", "none")]        // 8s 短任务：不做周期全校验
    [InlineData("00:04:59", "none")]        // 恰好不足 5min：同上
    [InlineData("00:05:00", "00:00:15")]    // 5min：/50=6s → 15s 下限
    [InlineData("00:08:00", "00:00:15")]    // 8min：/50=9.6s → 15s 下限
    [InlineData("00:30:00", "00:00:36")]    // 30min：/50=36s（< 上限 90s）
    [InlineData("01:00:00", "00:01:12")]    // 1h：72s——用户举例 /50 档
    [InlineData("06:00:00", "00:07:12")]    // 6h：432s（< 上限 min(30min, 18min)=18min）
    [InlineData("1.00:00:00", "00:28:48")]  // 24h：28.8min（< 30min 上限；显式"1天"防 h/d 歧义）
    [InlineData("100:00:00", "00:30:00")]   // 超长：30min 硬上限
    [InlineData("00:00:00", "00:01:12")]    // 未知时长（无 loop/手动停止）→ 按 1h 档
    public void IntervalFor_GradientTable(string expected, string interval)
    {
        var result = LocateRefresh.IntervalFor(TimeSpan.Parse(expected));
        if (interval == "none")
            Assert.Null(result);
        else
            Assert.Equal(TimeSpan.Parse(interval), result);
    }

    // ==== ② 徽章活性语义 ====

    [Fact]
    public void LocatedElement_NoBadge_HasBadgeFalse_BadgeAliveFalse()
    {
        var located = new LocatedElement(new A11yElement(), null);
        Assert.False(located.HasBadge);
        Assert.False(located.BadgeAlive()); // 无徽章=快校验不可用，恒 false（调用方退回短缓存）
    }

    [Fact]
    public void LocatedElement_AliveBadge_True_ThrowingOrEmptyBadge_False()
    {
        var alive = new LocatedElement(new A11yElement(), () => "7.7");
        Assert.True(alive.HasBadge);
        Assert.True(alive.BadgeAlive());

        // COM 异常=元素已死 → false（异常不外泄，快校验只回答"活/死"）
        var throwing = new LocatedElement(new A11yElement(), (Func<string?>?)(() => throw new COMException()));
        Assert.True(throwing.HasBadge);
        Assert.False(throwing.BadgeAlive());

        // rid 取不到（空）=身份不可证 → false
        var ridGone = new LocatedElement(new A11yElement(), () => null);
        Assert.False(ridGone.BadgeAlive());
    }

    private sealed class COMException : Exception { }

    // ==== ②b 活读路由：变化类数据属性走 live 直读；固有描述（快照不会冻结出假值）留 Axe ====

    [Theory]
    [InlineData("Value", true)]
    [InlineData("ValuePattern.Value", true)]
    [InlineData("RangeValue", true)]
    [InlineData("ToggleState", true)]
    [InlineData("Name", true)]
    [InlineData("IsEnabled", true)]
    [InlineData("ItemStatus", true)]
    [InlineData("HelpText", true)]
    [InlineData("ControlType", false)] // 元素固有描述
    [InlineData("ClassName", false)]
    [InlineData("AutomationId", false)]
    [InlineData("IsSelected", false)]
    public void IsLiveSupported_DataPropertiesLive_DescriptivePropertiesAxe(string property, bool expected)
        => Assert.Equal(expected, LocatedElement.IsLiveSupported(property));

    // ==== ③ Runner 读路径缓存行为 ====

    /// <summary>同步等待回放到终态（Runner 跑在后台 STA 线程）。</summary>
    private static TaskRunSnapshot RunToTerminal(RecordingTaskRunner runner)
    {
        var deadline = DateTime.Now.AddSeconds(15);
        runner.Start();
        while (runner.Snapshot.State is RecTaskRunState.Pending or RecTaskRunState.Running
               or RecTaskRunState.WaitingTrigger or RecTaskRunState.WaitingTimer)
        {
            if (DateTime.Now > deadline) throw new TimeoutException("回放 15 秒未到终态");
            Thread.Sleep(20);
        }
        return runner.Snapshot;
    }

    /// <summary>count 循环（countMode 时长贡献 0 → 梯度判短任务，不启动全校验线程）内 5 拍监控，
    /// 拍距 200ms——**超过** 150ms TTL，区分"徽章续命"与"短缓存"两种命中来源。</summary>
    private static RecordingTask MakeBeatingTask()
    {
        return new RecordingTask
        {
            Name = "定位缓存节奏",
            Steps = new List<StepNode>
            {
                new()
                {
                    Kind = StepKinds.Loop,
                    LoopEndMode = LoopEndModes.Count,
                    LoopCount = 5,
                    LoopIntervalMs = 200,
                    Children = new List<StepNode>
                    {
                        new()
                        {
                            Kind = StepKinds.Monitor,
                            Monitor = new MonitorStepSpec { ElementSpec = Spec, ElementName = "深度", Property = "IsEnabled" },
                            VarName = "v",
                        },
                    },
                },
            },
        };
    }

    [Fact]
    public void Runner_Cache_AliveBadge_OneResolveForWholeLoop()
    {
        // 活徽章：5 拍跨 1s（>150ms TTL）→ 快校验每拍 ~1ms 判活 → 全程只全量定位一次
        var calls = 0;
        var runner = new RecordingTaskRunner(MakeBeatingTask(),
            _ => throw new InvalidOperationException("无徽章旧解析器不应被走到"),
            locatedResolver: _ => { calls++; return new LocatedElement(new A11yElement(), () => "9.9"); });
        var snap = RunToTerminal(runner);

        Assert.Equal(RecTaskRunState.Completed, snap.State);
        Assert.Equal("False", runner.Variables["v"]); // fake 元素 IsEnabled=false 可直读，拍拍成功
        Assert.Equal(1, calls);
    }

    [Fact]
    public void Runner_Cache_DeadBadge_ReResolveEveryBeat()
    {
        // 死徽章：每拍快校验判死 → 当拍全量重定位（fail-closed：绝不复用死引用）
        var calls = 0;
        var runner = new RecordingTaskRunner(MakeBeatingTask(),
            _ => throw new InvalidOperationException("无徽章旧解析器不应被走到"),
            locatedResolver: _ => { calls++; return new LocatedElement(new A11yElement(), () => null); });
        var snap = RunToTerminal(runner);

        Assert.Equal(RecTaskRunState.Completed, snap.State);
        Assert.Equal(6, calls); // 预热 1 次（2026-12-24 循环定位预热，进缓存即判死不复用）+ 5 拍 5 次全量重定位
    }

    [Fact]
    public void Runner_Cache_NoBadge_FallsBackToTtlOnly()
    {
        // 无徽章回退现状：只注入旧解析器 → 150ms TTL 短缓存；拍距 200ms 超过 TTL → 每拍全量
        var calls = 0;
        var runner = new RecordingTaskRunner(MakeBeatingTask(),
            _ => { calls++; return new A11yElement(); });
        var snap = RunToTerminal(runner);

        Assert.Equal(RecTaskRunState.Completed, snap.State);
        Assert.Equal(5, calls);
    }
}
