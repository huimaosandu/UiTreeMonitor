// 监控任务配置：七要素模型
using System;
using System.Collections.Generic;
using UiTreeMonitor.Core.Filters;
using UiTreeMonitor.Core.Models;

namespace UiTreeMonitor.Core.Tasks;

/// <summary>监控目标的定位方式。</summary>
public enum TargetKind
{
    /// <summary>按进程名（自动取主窗口）</summary>
    Process,
    /// <summary>按窗口句柄（十进制或 0x 十六进制）</summary>
    WindowHandle,
    /// <summary>按窗口标题（模糊匹配）</summary>
    WindowTitle,
    /// <summary>按进程 Id 精确锚定（Value=十进制 pid；同名多进程歧义时用，取该 pid 面积最大的窗口；
    /// pid 失效——目标重启——返回 null，不静默降级回进程名的歧义匹配）</summary>
    ProcessId,
}

/// <summary>监控目标。</summary>
public sealed class MonitorTarget
{
    public TargetKind Kind { get; set; } = TargetKind.Process;
    public string Value { get; set; } = "";   // 进程名 / 句柄字符串 / 标题关键字
    public string? ElementName { get; set; }  // 可选：树内目标节点 Name（限定监控范围）
    public string? ElementAutomationId { get; set; }
    public string? ElementControlType { get; set; }

    /// <summary>结构索引路径（如 "0/3/1/5"）：从根到目标节点每级的子索引，用"/"分隔。
    /// 创建任务时记录，定位时纯结构下钻——不看 Name/AutoId（值变化、ID 重复均不影响），唯一锁定；
    /// 结构变化（增删兄弟节点）导致路径失效时自动降级为属性匹配。</summary>
    public string? ElementPath { get; set; }

    /// <summary>重启认亲锚（2026-12-21 拍板）：ProcessId 失效（目标重启）时，在**同进程名**的可见
    /// 顶层窗里按 ExpectedTitle 精确认亲——恰好一个命中才采纳，0 个或多个（同名多实例/标题漂移）
    /// 仍返回 null：不稀释"宁漏勿错"。捕获 spec v3 已持久化 proc/title，回放端（RunMonitorStepTask）填入。</summary>
    public string? RestartFallbackProc { get; set; }
    public string? ExpectedTitle { get; set; }

    public override string ToString() => $"{Kind}:{Value}";
}

/// <summary>监控任务完整配置（七要素）。</summary>
public sealed class MonitorTaskConfig
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";

    // 要素1：目标
    public MonitorTarget Target { get; set; } = new();

    // 要素2：属性
    public IReadOnlyList<string> Properties { get; set; } = new[] { UiProperties.Name, UiProperties.Value };

    // 要素2.5：直读路线（watch 式契约）——LiveRead=true 时首拍全树锚定，此后每拍按缓存结构路径
    // 下行直读 live 属性，不再全树抓取（真节拍：配置 100ms 即 100ms）。属性限直读支持集。
    public bool LiveRead { get; set; } = false;

    // 同步截图槽（跑在监控线程、与采样同一拍）：每 N 拍截一张目标元素区域（PrintWindow 离屏，
    // 遮挡免疫），图与该拍监控值同一时刻——监控/截图数据零相位差。0 或空目录 = 关。
    // ★ 截图目标与监控目标可以不是同一个元素：定位身份独立配置（同一目标窗内），
    //   首拍全树锚定时一并定位；全部为空 = 回退截监控元素自身矩形。
    public int SyncScreenshotEveryN { get; set; } = 0;
    public string SyncScreenshotDir { get; set; } = "";
    public string? SyncScreenshotElementPath { get; set; }        // 结构路径 "0/3/1"（可选）
    public string? SyncScreenshotElementName { get; set; }
    public string? SyncScreenshotElementAutomationId { get; set; }
    public string? SyncScreenshotElementControlType { get; set; }

    // 要素3：过滤
    public FilterSet Filter { get; set; } = new();

    /// <summary>值提取规则（每条：标记对如 "@@"，或正则 "re:(\d+\.?\d*)"）。
    /// 空列表 = 不提取，值1=原始值；N 条规则 → 采样记录展开为 值1..值N。</summary>
    public IReadOnlyList<string> Extractors { get; set; } = Array.Empty<string>();

    // 要素4：触发器
    public ITriggerSpec Trigger { get; set; } = new ImmediateTriggerSpec();

    // 要素5：定时器（采集间隔）
    public TimerSpec Timer { get; set; } = new() { IntervalMs = 1000 };

    // 要素6：时间器（任务生命周期）
    public TimeBoxSpec TimeBox { get; set; } = new();

    // 要素7：结束条件
    public IStopConditionSpec StopCondition { get; set; } = new NeverStopSpec();

    // 导出
    public string OutputDirectory { get; set; } = "";
    public bool AutoExportOnStop { get; set; } = true;
}

/// <summary>一次采样记录。</summary>
public sealed record SampleRecord(
    DateTime Timestamp,
    int NodeId,
    string NodePath,
    string Property,
    string Value);
