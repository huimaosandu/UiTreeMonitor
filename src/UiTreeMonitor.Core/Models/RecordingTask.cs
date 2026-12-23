// 录制任务模型：树形步骤（可嵌套循环/触发器容器）+ 任务 JSON 持久化
using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace UiTreeMonitor.Core.Models;

/// <summary>步骤节点类型。</summary>
public static class StepKinds
{
    public const string Action = "action";     // 一条录制的 ActionRecord
    public const string Loop = "loop";         // 循环体（子步骤重复，结束条件见 LoopEndModes）
    public const string Delay = "delay";       // 固定延时
    public const string Timer = "timer";       // 定时触发：等到指定时刻再继续
    public const string Trigger = "trigger";   // 元素监控触发：条件满足后执行子步骤（无子步骤=纯等待点）
    public const string Screenshot = "screenshot"; // 元素截图：按 spec 定位目标元素并对其区域截图保存
    public const string Notification = "notify";   // Windows 弹窗通知：运行到此步弹出通知（默认=执行进度，可自定义文案）
    public const string Prompt = "prompt";         // 用户弹窗：暂停任务等待用户确认（是/否）或输入（文本/数值）
    public const string ReadValue = "readvalue";   // 读值：按 spec 定位元素读属性值，存入任务变量（UI 入口已移除；引擎保留=旧任务仍可运行）
    public const string Calc = "calc";             // 计算：算术表达式（可引用 {变量}）求值，结果存入任务变量
    public const string Condition = "condition";   // 条件判断：左值 条件 右值（可引用 {变量}），满足才执行子步骤
    public const string SetVar = "setvar";         // 设置变量：字面值（可引用 {变量}）直接存入（UI 入口已移除——声明走任务级变量列表；引擎保留=旧任务仍可运行）
    public const string Monitor = "monitor";       // 监控采样：按间隔持续采样元素属性一段时间，数据落盘（与任务管理页监控同根同源——烧杯捕获即插入本步骤）
    public const string Parallel = "parallel";     // 并行组：子步骤各自线程并发执行，全部结束才继续（任一失败=组失败）
}

/// <summary>条件判断的比较运算符（存储值即为 JSON 值；变量/表达式求值后比较，
/// 数值可解析则按数值比较，否则按字符串）。成员名用 Equal/NotEqual 避免遮蔽 object.Equals。</summary>
public static class ConditionOps
{
    public const string Equal = "=";
    public const string NotEqual = "≠";
    public const string Contains = "包含";
    public const string Greater = ">";
    public const string GreaterOrEqual = "≥";
    public const string Less = "<";
    public const string LessOrEqual = "≤";
}

/// <summary>弹窗步骤的交互模式。</summary>
public static class PromptModes
{
    public const string Ok = "ok";         // 仅提示 + 确定（用户确认后继续）
    public const string YesNo = "yesno";   // 是 / 否 二选一（应答记录进步骤结果）
    public const string Text = "text";     // 输入文本（输入记录进步骤结果）
    public const string Number = "number"; // 输入数值（非数字输入=该步骤失败）
}

/// <summary>循环结束条件模式。</summary>
public static class LoopEndModes
{
    public const string Count = "count";           // 按次数：重复 LoopCount 轮（默认，旧任务 JSON 无此字段即 count）
    public const string Duration = "duration";     // 按运行时长：自循环启动起累计 LoopDurationMs 毫秒后停
    public const string Deadline = "deadline";     // 按截至时间：到 LoopDeadline 时刻停（已过=跳过循环体）
}

/// <summary>spec v3 双路线（spec-v3-双路线契约方案.md）：录制时判定并固化，运行时按声明走、校验不过就拒跑，
/// 永不降级。structure=UIA 逐层身份（path+sig+rid）；pixels=窗口标题+录制时 rect+相对动作点（物理点击）。</summary>
public static class Routes
{
    public const string Structure = "structure";
    public const string Pixels = "pixels";

    /// <summary>路线名（灰字列/日志/错误提示用；未知值按 structure 记账）。</summary>
    public static string DisplayName(string route) => route == Pixels ? Pixels : Structure;
}

/// <summary>定位串前缀 → 路线的判定（录制端把 ActionRecord 入树时填 StepNode.Route 用）。
/// 仅 spec:v3 带 route 声明；旧格式（v1/v2/coord:v1）按 structure 记账——回放端对旧格式显式拒绝，
/// 这里不猜 pixels，宁可记账口径单一。</summary>
public static class StepRoutes
{
    public static string FromSpec(string? elementSpec)
    {
        if (string.IsNullOrEmpty(elementSpec) || !elementSpec.StartsWith("spec:v3|", StringComparison.Ordinal))
            return Routes.Structure;
        foreach (var seg in elementSpec.Split('|'))
        {
            if (seg.Length > 6 && seg.StartsWith("route=", StringComparison.Ordinal))
                return seg[6..] == Routes.Pixels ? Routes.Pixels : Routes.Structure;
        }
        return Routes.Structure; // v3 串缺 route（录制端 bug）→ 按 structure 记账，回放端另有缺 route 拒绝
    }
}

/// <summary>通用元素监控触发器配置（录制任务触发步骤）。</summary>
public sealed class ElementTriggerSpec
{
    /// <summary>目标元素定位（spec:v2|… 或 coord:v1|x,y，与录制记录同格式）。</summary>
    public string ElementSpec { get; set; } = "";
    /// <summary>元素显示名（配置时快照，仅展示用）。</summary>
    public string ElementName { get; set; } = "";
    /// <summary>监控属性：Name / Value / RangeValue / ToggleState / ExpandCollapseState / IsEnabled</summary>
    public string Property { get; set; } = "Value";
    /// <summary>条件：Equals / NotEquals / Contains / Changed / Greater / Less</summary>
    public string Condition { get; set; } = "Equals";
    /// <summary>期望值（Changed 条件忽略）。</summary>
    public string? ExpectedValue { get; set; }
    /// <summary>超时秒数（0=无限等待；超时该步骤失败）。</summary>
    public int TimeoutSec { get; set; } = 60;
    /// <summary>轮询间隔毫秒。</summary>
    public int PollIntervalMs { get; set; } = 300;

    // ==== pixels 帧差通道（spec v3 阶段④；仅 ElementSpec 为 spec:v3|route=pixels 时生效）====
    /// <summary>触发阈值：动作点邻域变化像素占比 ≥ 此值（百分比，1=1%）算一次"超阈"采样。</summary>
    public double PixelsThresholdPct { get; set; } = 1.0;
    /// <summary>去抖：连续 N 次采样均超阈才触发（默认 2，拍板 §3.5）。</summary>
    public int PixelsDebounce { get; set; } = 2;

    /// <summary>触发目标是否 pixels 帧差通道（ElementSpec 声明的 route=pixels）。</summary>
    public bool IsPixels => StepRoutes.FromSpec(ElementSpec) == Routes.Pixels;

    /// <summary>深拷贝（保存任务的步骤克隆用；新增字段必须同步加进 Clone——漏字段=保存即静默丢配置）。</summary>
    public ElementTriggerSpec Clone() => new()
    {
        ElementSpec = ElementSpec, ElementName = ElementName, Property = Property,
        Condition = Condition, ExpectedValue = ExpectedValue,
        TimeoutSec = TimeoutSec, PollIntervalMs = PollIntervalMs,
        PixelsThresholdPct = PixelsThresholdPct, PixelsDebounce = PixelsDebounce,
    };
}

/// <summary>读值步骤的目标配置（spec + 属性；与触发器配置同构但独立，避免 Trigger 字段语义混淆）。</summary>
public sealed class ReadValueSpec
{
    /// <summary>目标元素定位（spec:v2|…，烧杯捕获）。</summary>
    public string ElementSpec { get; set; } = "";
    /// <summary>元素显示名（捕获时快照，仅展示用）。</summary>
    public string ElementName { get; set; } = "";
    /// <summary>读取属性：Name / Value / RangeValue / ToggleState / ExpandCollapseState / IsEnabled</summary>
    public string Property { get; set; } = "Value";

    /// <summary>深拷贝（同 ElementTriggerSpec.Clone 的新增字段纪律）。</summary>
    public ReadValueSpec Clone() => new()
    {
        ElementSpec = ElementSpec, ElementName = ElementName, Property = Property,
    };
}

/// <summary>监控采样步骤配置（单拍语义，2026-12-21 拍板）：读一次属性 → 提取规则出值 → 存入步骤变量
/// （StepNode.VarName，与读值/计算/设置变量同一变量总线）。节奏不归步骤内部——重复采样/同拍截图
/// 由外层 循环/并行组 编排（内部 采集间隔/监控时长 循环已废弃；旧任务 JSON 的多余字段反序列化时忽略）。</summary>
public sealed class MonitorStepSpec
{
    /// <summary>目标元素定位（spec:v2|…，烧杯捕获；回放端经 ResolveBySpec 解析定位）。</summary>
    public string ElementSpec { get; set; } = "";
    /// <summary>元素显示名（捕获时快照，仅展示用）。</summary>
    public string ElementName { get; set; } = "";
    /// <summary>监控目标属性（Properties 属性名或 Pattern 子属性路径，如 ValuePattern.Value）。</summary>
    public string Property { get; set; } = "ValuePattern.Value";
    /// <summary>值提取规则（锚点正则 / re:正则），空=存原始值。多条依次产出 值1..值N，值1 存变量
    /// （{varName}），值2..N 存 {varName.2}..{varName.N}（TaskExpression.VarPattern 的点号子引用）。</summary>
    public List<string> Extractors { get; set; } = new();
    /// <summary>回放结束后自动保存采样数据为 CSV（文件落 <see cref="MonitorDataExport.SaveDirectory"/>）。</summary>
    public bool AutoSaveData { get; set; } = false;
    /// <summary>随数据一并生成 HTML 绘图报告（数值列画折线；依赖 AutoSaveData，联动勾选）。</summary>
    public bool AutoReport { get; set; } = false;
    /// <summary>目标顶层窗口名（烧杯捕获时固化；项1"监控窗口"同源契约的数据源——编辑弹窗只读展示，
    /// 旧任务无此字段=空，编辑显示占位提示，重录后固化）。</summary>
    public string WindowName { get; set; } = "";

    /// <summary>深拷贝（同 ElementTriggerSpec.Clone 的新增字段纪律：漏字段=保存即静默丢配置）。</summary>
    public MonitorStepSpec Clone() => new()
    {
        ElementSpec = ElementSpec, ElementName = ElementName, Property = Property,
        Extractors = new List<string>(Extractors),
        AutoSaveData = AutoSaveData, AutoReport = AutoReport, WindowName = WindowName,
    };
}

/// <summary>VarChange.Before 的"执行前不存在"哨兵（变量值本身可以是任意字符串，不能用空串判新）。</summary>
public static class VarChangeTracker
{
    public const string MissingSentinel = "\u0000__missing__";
}

/// <summary>单个变量在一次步骤执行前后的变化（查看结果弹窗的"传入/传出"区，项2）。
/// 会话态不入任务文件（StepNode.LastVarChanges）。</summary>
public sealed record VarChange(string Name, string Before, string After)
{
    /// <summary>该变量是本步新产生的（执行前不存在）。</summary>
    public bool IsNew => Before == VarChangeTracker.MissingSentinel;

    /// <summary>呈现分类（查看结果弹窗）：改写=传出（被本步改写）；新增=本步产生；引用=传入（只读引用）。</summary>
    public string KindText => IsNew ? "新增" : Before == After ? "引用" : "改写";
}

/// <summary>树形步骤节点（loop/trigger/condition 可含子步骤=多层嵌套）。</summary>
public sealed class StepNode
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Kind { get; set; } = StepKinds.Action;
    public bool IsEnabled { get; set; } = true;
    /// <summary>spec v3 双路线声明（Routes）：录制时判定并固化（structure=UIA 逐层身份 / pixels=窗口锚点物理点击），
    /// 运行时按声明走、不降级。灰字列/日志/错误提示带路线名。</summary>
    public string Route { get; set; } = Routes.Structure;

    public ActionRecord? Action { get; set; }            // Kind=action
    public int LoopCount { get; set; } = 2;              // Kind=loop（endMode=count）循环轮数
    public int LoopIntervalMs { get; set; } = 500;       // Kind=loop 每轮间隔
    public string LoopEndMode { get; set; } = LoopEndModes.Count;      // Kind=loop 结束条件模式
    public int LoopDurationMs { get; set; } = 60_000;    // Kind=loop（endMode=duration）运行时长（毫秒）
    public DateTime LoopDeadline { get; set; } = DateTime.Now.AddHours(1); // Kind=loop（endMode=deadline）截至时刻
    public int DelayMs { get; set; } = 1000;             // Kind=delay
    public DateTime TriggerAt { get; set; } = DateTime.Now.AddHours(1); // Kind=timer
    public ElementTriggerSpec? Trigger { get; set; }     // Kind=trigger
    public string ScreenshotSpec { get; set; } = "";     // Kind=screenshot 目标元素定位（spec:v2|…|rid=…）
    public string ScreenshotName { get; set; } = "";     // Kind=screenshot 目标元素显示名（配置时快照）
    public string ScreenshotDir { get; set; } = "";      // Kind=screenshot 保存目录（可 {变量}，运行期替换后创建）
    public string ScreenshotFile { get; set; } = "";     // Kind=screenshot 文件名模板（可 {变量}，无扩展名自动补 .png；空=img-时间戳.png）
    public bool ScreenshotFastMode { get; set; } = false; // Kind=screenshot 并行/快速模式：跳过高亮与延时，定位后立即拍（项3：与并行组监控同拍）
    public string NotifyTitle { get; set; } = "";        // Kind=notify 通知标题（空=任务名）
    public string NotifyText { get; set; } = "";         // Kind=notify 通知正文（空=默认：任务名 + 执行进度）
    public int NotifyDurationSec { get; set; } = 3;      // Kind=notify 自动关闭秒数（0=常驻，点一下才关；默认 3 秒）
    public string PromptMode { get; set; } = PromptModes.Ok;   // Kind=prompt 交互模式（PromptModes）
    public string PromptTitle { get; set; } = "";        // Kind=prompt 弹窗标题（空=任务名）
    public string PromptText { get; set; } = "";         // Kind=prompt 弹窗说明文字
    public string PromptDefault { get; set; } = "";      // Kind=prompt 输入框默认值（text/number 模式）
    public ReadValueSpec? ReadValueTarget { get; set; }  // Kind=readvalue 读值目标（spec+属性）
    public MonitorStepSpec? Monitor { get; set; }        // Kind=monitor 监控采样配置（spec+属性+间隔+时长+提取规则）
    public string VarName { get; set; } = "";            // Kind=readvalue/calc/setvar/prompt 存入的任务变量名（运行期字典）
    public string VarValue { get; set; } = "";           // Kind=setvar 存入的值（字面文本，可引用 {变量}；算术用 calc）
    public string CalcExpression { get; set; } = "";     // Kind=calc 算术表达式，可引用 {变量}
    public string ConditionLeft { get; set; } = "";      // Kind=condition 左值（数值/文本/{变量}）
    public string ConditionOp { get; set; } = ConditionOps.Equal;   // Kind=condition 比较运算符（ConditionOps）
    public string ConditionRight { get; set; } = "";     // Kind=condition 右值（数值/文本/{变量}）
    public List<StepNode> Children { get; set; } = new(); // loop/trigger/condition 子步骤

    /// <summary>深拷贝（保存任务=对内存树做快照，克隆漏字段=配置静默丢失。
    /// ★ 新增属性必须同步加进此处——这是字段清单与模型定义唯一的就近对照点）。</summary>
    public StepNode Clone() => new()
    {
        Id = Id, Kind = Kind, IsEnabled = IsEnabled, Route = Route,
        Action = Action,                       // ActionRecord 不可变使用：录制后不再改写，共享引用安全
        LoopCount = LoopCount, LoopIntervalMs = LoopIntervalMs,
        LoopEndMode = LoopEndMode, LoopDurationMs = LoopDurationMs, LoopDeadline = LoopDeadline,
        DelayMs = DelayMs, TriggerAt = TriggerAt,
        Trigger = Trigger?.Clone(),
        ScreenshotSpec = ScreenshotSpec, ScreenshotName = ScreenshotName,
        ScreenshotDir = ScreenshotDir, ScreenshotFile = ScreenshotFile, ScreenshotFastMode = ScreenshotFastMode,
        NotifyTitle = NotifyTitle, NotifyText = NotifyText, NotifyDurationSec = NotifyDurationSec,
        PromptMode = PromptMode, PromptTitle = PromptTitle, PromptText = PromptText, PromptDefault = PromptDefault,
        ReadValueTarget = ReadValueTarget?.Clone(),
        Monitor = Monitor?.Clone(),
        VarName = VarName, VarValue = VarValue, CalcExpression = CalcExpression,
        ConditionLeft = ConditionLeft, ConditionOp = ConditionOp, ConditionRight = ConditionRight,
        Children = Children.ConvertAll(c => c.Clone()),
    };

    /// <summary>最近一次运行结果（通知/弹窗步骤的应答与输入；非序列化——运行态不入任务文件）。</summary>
    [JsonIgnore]
    public string RunResult { get; set; } = "";

    /// <summary>最近一次执行的变量变化（传入=引用到的旧值 / 传出=被本步改写的新值；项2 查看结果弹窗）。
    /// Runner 在 ExecuteNode 前后各取 VarsSnapshot 比对产出；会话态不入任务文件。</summary>
    [JsonIgnore]
    public List<VarChange>? LastVarChanges { get; set; }

    /// <summary>最近一次执行的数据产物路径（截图 png / 监控 csv·html，项2"打开所在文件夹"；会话态）。</summary>
    [JsonIgnore]
    public List<string> LastArtifacts { get; set; } = new();

    /// <summary>列表显示主文本（TreeView 行）。</summary>
    [JsonIgnore]
    public string DisplayText => Kind switch
    {
        StepKinds.Loop => LoopEndText() + (LoopIntervalMs > 0 ? $"（每轮间隔 {LoopIntervalMs}ms）" : ""),
        StepKinds.Delay => $"⏱ 延时 {DelayMs}ms",
        StepKinds.Timer => $"⏰ 定时 {TriggerAt:yyyy-MM-dd HH:mm:ss}",
        StepKinds.Trigger => Trigger is null
            ? "⚗ 触发器（未配置）"
            : Trigger.IsPixels
                ? $"⚗ 触发器（pixels）：{Brief(Trigger.ElementName)} 动作点邻域变化 ≥{Trigger.PixelsThresholdPct:0.#}%（连续 {Trigger.PixelsDebounce} 次）"
                : $"⚗ 触发器：{Brief(Trigger.ElementName)} 的 {Trigger.Property} {CondText(Trigger.Condition)} {(Trigger.Condition == "Changed" ? "" : Trigger.ExpectedValue ?? "")}",
        StepKinds.Screenshot => string.IsNullOrEmpty(ScreenshotSpec)
            ? "📷 截图（未配置）"
            : $"📷 截图 {ScreenshotName}{(ScreenshotFastMode ? "（快速）" : "")}",
        StepKinds.Notification => string.IsNullOrEmpty(NotifyText)
            ? "🔔 通知（默认：执行进度）"
            : $"🔔 通知 {Brief(NotifyText)}",
        StepKinds.ReadValue => string.IsNullOrEmpty(VarName) ? "📥 读值（未配置）"
            : $"📥 读值 {ReadValueTarget?.ElementName ?? "(元素)"}.{ReadValueTarget?.Property ?? "Value"} → {{{VarName}}}",
        StepKinds.Monitor => Monitor is null || string.IsNullOrEmpty(Monitor.ElementSpec)
            ? "📡 监控采样（未配置）"
            : $"📡 监控采样 {Brief(Monitor.ElementName)} 的 {Monitor.Property} → {{{VarName}}}",
        StepKinds.Parallel => $"⚡ 并行组（{Children.Count} 个子步骤同时执行）",
        StepKinds.Calc => string.IsNullOrEmpty(VarName) ? "🧮 计算（未配置）"
            : $"🧮 计算 {{{VarName}}} = {Brief(CalcExpression, 40)}",
        StepKinds.Condition => $"🔀 条件 {Brief(ConditionLeft, 30)} {ConditionOp} {Brief(ConditionRight, 30)}（满足才执行 {Children.Count} 个子步骤）",
        StepKinds.SetVar => string.IsNullOrEmpty(VarName) ? "📦 变量（未配置）"
            : $"📦 变量 {{{VarName}}} = {Brief(VarValue, 40)}",
        StepKinds.Prompt => PromptMode switch
        {
            // 项7：输入类弹窗存变量时统一 {变量} 形态展示
            PromptModes.YesNo => $"💬 弹窗：是/否确认 {(string.IsNullOrEmpty(PromptText) ? "" : Brief(PromptText))}",
            PromptModes.Text => $"💬 弹窗：输入文本 {(string.IsNullOrEmpty(PromptText) ? "" : Brief(PromptText))}{(string.IsNullOrEmpty(VarName) ? "" : $" → {{{VarName}}}")}",
            PromptModes.Number => $"💬 弹窗：输入数值 {(string.IsNullOrEmpty(PromptText) ? "" : Brief(PromptText))}{(string.IsNullOrEmpty(VarName) ? "" : $" → {{{VarName}}}")}",
            _ => "💬 弹窗：用户确认",
        },
        _ => Action is null ? "(空动作)" : $"{Action.PatternName}.{Action.MethodName} {Brief(Action.ElementName)}",
    };

    /// <summary>元素名压成单行并截断：UIA 的 Name 可能是整篇文档（带成百上千个换行），
    /// 直接拼进 TreeView 行会把行高撑到几千像素、整窗布局变形。</summary>
    private static string Brief(string? text, int max = 60)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var s = System.Text.RegularExpressions.Regex.Replace(text, @"[\r\n\t]+", " ");
        s = System.Text.RegularExpressions.Regex.Replace(s, @" {2,}", " ").Trim();
        return s.Length <= max ? s : string.Concat(s.AsSpan(0, max - 1), "…");
    }

    /// <summary>循环结束条件显示（×N 次 / ≤时长 / 至时刻）。</summary>
    private string LoopEndText() => LoopEndMode switch
    {
        LoopEndModes.Duration => $"🔁 循环 ≤{FormatDuration(LoopDurationMs)}",
        LoopEndModes.Deadline => $"🔁 循环 至 {LoopDeadline:HH:mm:ss}",
        _ => $"🔁 循环 ×{LoopCount}",
    };

    /// <summary>循环是否还有下一轮：count=已跑轮数未达；duration=启动至今未满时长；deadline=未到截至时刻。
    /// ★ 每轮开始前（含第 1 轮）判定——截至时刻已过=跳过整个循环体（与定时步骤"已过立即继续"同语义）。</summary>
    public bool LoopHasMoreRounds(int completedRounds, DateTime startedAt) => LoopEndMode switch
    {
        LoopEndModes.Duration => (DateTime.Now - startedAt).TotalMilliseconds < LoopDurationMs,
        LoopEndModes.Deadline => DateTime.Now < LoopDeadline,
        _ => completedRounds < LoopCount,
    };

    /// <summary>毫秒 → 人类可读时长（整除取大单位：h/min/s，否则 ms）。</summary>
    public static string FormatDuration(int ms) =>
        ms >= 3_600_000 && ms % 3_600_000 == 0 ? $"{ms / 3_600_000}h"
        : ms >= 60_000 && ms % 60_000 == 0 ? $"{ms / 60_000}min"
        : ms >= 1_000 && ms % 1_000 == 0 ? $"{ms / 1_000}s"
        : $"{ms}ms";

    /// <summary>次文本（结果/参数摘要）。
    /// ★ 灰字列与日志一致性契约：跑过的步骤显示真实运行结果（RunResult/Action.Result），
    /// 没跑过才显示中性配置提示——运行结果只进日志不回写节点的缺陷已两度出现（截图 520d3b0、本批五类）。</summary>
    [JsonIgnore]
    public string DetailText => Kind == StepKinds.Action
        // 灰字列带路线名（spec v3 契约：structure/pixels 一眼可辨）
        ? $"[{Routes.DisplayName(Route)}] " + (Action?.Result
            ?? (Action?.Parameters is { Length: > 0 } ? string.Join(", ", Action.Parameters) : ""))
        : Kind == StepKinds.Trigger && Trigger is not null
            ? RunOr($"超时 {Trigger.TimeoutSec}s" + (Children.Count > 0 ? $"，子步骤 {Children.Count} 个" : "（纯等待点）"))
            : Kind == StepKinds.Loop ? RunOr($"子步骤 {Children.Count} 个")
            : Kind == StepKinds.Screenshot ? RunOr($"保存目录 {ScreenshotDir}")
            : Kind is StepKinds.Notification or StepKinds.Prompt ? RunResult
            : Kind == StepKinds.Condition ? RunOr($"子步骤 {Children.Count} 个（不满足=整段跳过）")
            : Kind == StepKinds.SetVar ? RunOr($"存入变量 {{{VarName}}}")
            : Kind == StepKinds.Calc ? RunOr($"表达式：{CalcExpression}")
            : Kind == StepKinds.ReadValue ? RunOr($"存入变量 {{{VarName}}}")
            : Kind == StepKinds.Monitor ? RunOr(
                Monitor is null ? "未配置" : $"存入变量 {{{VarName}}}（提取规则 {Monitor.Extractors.Count} 条）")
            : Kind == StepKinds.Parallel ? RunOr($"子步骤 {Children.Count} 个（同时执行，全部结束才继续）")
            : Kind is StepKinds.Delay or StepKinds.Timer ? RunResult : "";

    /// <summary>RunResult 非空=跑过 → 显示真实结果；空=没跑过 → 配置提示。</summary>
    private string RunOr(string fallback) => RunResult.Length > 0 ? RunResult : fallback;

    private static string CondText(string c) => c switch
    {
        "Equals" => "=", "NotEquals" => "≠", "Contains" => "包含",
        "Changed" => "发生变化", "Greater" => ">", "Less" => "<", _ => c,
    };
}

/// <summary>任务级变量声明（变量列表统一管理；运行启动时按声明注入初值——变量是步骤间的通用数据总线：
/// 输入侧步骤参数以 {名} 引用，输出侧读值/计算/弹窗/截图路径写回）。</summary>
public sealed class TaskVariable
{
    /// <summary>变量名（字母/下划线开头，仅字母数字下划线；任务内唯一，不区分大小写）。</summary>
    public string Name { get; set; } = "";
    /// <summary>初值（字面文本；运行启动时注入，步骤运行期可覆盖）。</summary>
    public string DefaultValue { get; set; } = "";
    /// <summary>用途说明（仅展示用）。</summary>
    public string Note { get; set; } = "";
    /// <summary>变量类型（VarTypes）：赋值侧按类型 fail-closed 校验——数值变量被写入文本时
    /// 在写入那一步立即失败，而不是静默存错传到条件判断才炸出难懂的错。</summary>
    public string Type { get; set; } = VarTypes.Text;
}

/// <summary>变量类型常量与校验（值仍以字符串存储，类型约束写入格式）。</summary>
public static class VarTypes
{
    public const string Text = "string";
    public const string Number = "number";
    public const string Bool = "bool";

    /// <summary>类型中文名（UI 显示/报错文案）。</summary>
    public static string DisplayName(string type) => type switch
    {
        Number => "数值", Bool => "布尔", _ => "字符串",
    };

    /// <summary>校验 value 是否符合声明类型：null=合法；否则错误说明（如"须为数值（如 42、-1.5）"）。</summary>
    public static string? Validate(string type, string value) => type switch
    {
        Number => double.TryParse(value, System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out _)
                ? null : "须为数值（如 42、-1.5）",
        Bool => bool.TryParse(value, out _) ? null : "须为 True/False",
        _ => null, // 字符串=任意文本
    };
}

/// <summary>录制任务（树形步骤脚本，JSON 落盘于 exe 目录 RecordingTasks\）。</summary>
public sealed class RecordingTask
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "未命名任务";
    public DateTime CreatedAt { get; set; } = DateTime.Now;
    public DateTime UpdatedAt { get; set; } = DateTime.Now;
    /// <summary>录制来源模式（"uia"=UIA 语义 / "input"=鼠标键盘），仅提示用。</summary>
    public string Mode { get; set; } = "uia";
    /// <summary>任务变量声明表（启动时注入初值；编辑经右键"变量列表"对话框）。</summary>
    public List<TaskVariable> Variables { get; set; } = new();
    public List<StepNode> Steps { get; set; } = new();

    public string ToJson() => JsonSerializer.Serialize(this, JsonOpts);
    public static RecordingTask? FromJson(string json)
    {
        try { return JsonSerializer.Deserialize<RecordingTask>(json, JsonOpts); }
        catch { return null; }
    }

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };
}
