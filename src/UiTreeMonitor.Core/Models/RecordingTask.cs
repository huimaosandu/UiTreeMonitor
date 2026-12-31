// 录制任务模型：树形步骤（可嵌套循环/触发器容器）+ 任务 JSON 持久化
using System;
using System.Collections.Generic;
using System.Linq;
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
    public const string Condition = "condition";   // 条件判断结构容器（子级=ConditionBranch 分支行；旧任务平铺链兼容）
    public const string ConditionBranch = "conditionbranch"; // 条件分支行（if/elif/else；只作条件容器子级，子级=该分支动作步骤）
    public const string SetVar = "setvar";         // 设置变量：字面值（可引用 {变量}）直接存入（UI 入口已移除——声明走任务级变量列表；引擎保留=旧任务仍可运行）
    public const string Monitor = "monitor";       // 监控采样：按间隔持续采样元素属性一段时间，数据落盘（与任务管理页监控同根同源——烧杯捕获即插入本步骤）
    public const string Parallel = "parallel";     // 并行组：子步骤各自线程并发执行，全部结束才继续（任一失败=组失败）
    // ==== 响应动作（项5 控制信号节点族，2026-12-23 批2）：无配置字段，执行即向执行栈发信号 ====
    public const string Break = "break";           // 退出循环：终止最近外层 循环/触发器 等待，继续容器后（无外层容器=跳过并记账）
    public const string Continue = "continue";     // 进入下一轮：跳过本轮剩余子步骤，直接到下一轮判定（触发器内=结束等待）
    public const string StopTask = "stop";         // 停止任务：全任务终止（按正常完成记账，不判失败）
    public const string Goto = "goto";             // 步骤跳转：向前跳到同层更后面的兄弟步骤继续（只许向后跳=防死循环；编辑期+运行期双重 fail-closed）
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

/// <summary>触发器条件专属运算符（20261225 触发变量重构；存储值即为 JSON 值，与 ConditionOps 同先例）。
/// 布尔=为真/为假（无右值）；文本=不包含/正则匹配；大小比较与等于/包含复用 ConditionOps。</summary>
public static class TriggerOps
{
    public const string IsTrue = "为真";
    public const string IsFalse = "为假";
    public const string NotContains = "不包含";
    public const string Regex = "正则匹配";
}

/// <summary>比较类型（项6，2026-12-23 批3）：显式指定条件/触发器条件两侧按什么类型比较。
/// Auto=旧行为（双侧可解析数值按数值比，否则文本比），兼容旧任务默认值。</summary>
public static class CompareModes
{
    public const string Auto = "auto";
    public const string Number = "number";
    public const string Text = "text";
    public const string TextIgnoreCase = "textIgnoreCase";
    public const string Bool = "bool";

    /// <summary>类型中文名（UI 显示/报错文案）。</summary>
    public static string DisplayName(string mode) => mode switch
    {
        Number => "数值", Text => "文本", TextIgnoreCase => "文本（忽略大小写）", Bool => "布尔", _ => "自动",
    };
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

/// <summary>通用触发器触发源（项4，2026-12-23 批2）：时间 / 变量状态 / 元素事件——多条件组合，
/// 旧触发器（元素属性轮询与 pixels 帧差）保持原 spec 与执行通道不动（共存兼容，旧任务不重录）。</summary>
public static class TriggerSources
{
    public const string Time = "time";         // ⏰ 时间：间隔（等够 N ms）或绝对时刻
    public const string Var = "var";           // 📊 变量/状态：{表达式} 与阈值比较（比较符复用 ConditionOps）
    public const string Element = "element";   // ⚡ 元素事件：出现 / 消失 / 属性变化
    public const string Key = "key";           // ⌨ 键盘：按下快捷键组合即满足（GetAsyncKeyState 全局轮询+上升沿，20261230）
}

/// <summary>条件步骤的链角色（20261230 if/elseif/else）：if=条件判断（链头，语义与旧版单条件完全一致）；
/// elseif/else 必须紧跟在链头之后（同一父列表内连续的条件节点构成一条链），单独出现=运行期 fail-closed。
/// JSON 可选字段，旧任务缺省=if（行为零变化）。</summary>
public static class CondRoles
{
    public const string If = "if";
    public const string ElseIf = "elseif";
    public const string Else = "else";

    /// <summary>分支链结构校验（20261230 行式编辑器确认前单源）：n 行必须构成 if → elif… → else。
    /// 1 行=只有 if；2 行=if+else；3 行及以上=if + elif…（中间全 elif）+ else（末行兜底）。
    /// 返回 null=通过；否则=给用户看的错误文案（fail-closed：不自动改角色，谁配置谁纠正）。</summary>
    public static string? ValidateChain(IReadOnlyList<string> roles)
    {
        if (roles.Count == 0) return "至少保留一行分支（首行固定为 if）";
        if (roles[0] != If) return "第 1 行必须是 if（分支链头）";
        for (var i = 1; i < roles.Count - 1; i++)
            if (roles[i] != ElseIf) return $"第 {i + 1} 行必须是 elif（中间分支；else 兜底只能在末行）";
        if (roles.Count >= 2 && roles[^1] != Else)
            return $"第 {roles.Count} 行必须是 else（末行兜底：在该行角色下拉选 else 即可通过）";
        return null;
    }
}

/// <summary>通知级别（20261230 四级颜色）：toast 强调条+标题着色；JSON 可选字段，旧任务/未知值=信息蓝。</summary>
public static class NotifyLevels
{
    public const string Info = "info";         // 🔵 信息（默认）
    public const string Success = "success";   // 🟢 成功
    public const string Fail = "fail";         // 🔴 失败
    public const string Warn = "warn";         // 🟠 警告
}

/// <summary>时间源模式。</summary>
public static class TriggerTimeModes
{
    public const string Interval = "interval";   // 等待开始后经过 IntervalMs 即满足
    public const string Absolute = "absolute";   // 到达 At 时刻即满足（已过=立即满足）
}

/// <summary>元素事件种类。</summary>
public static class TriggerEvents
{
    public const string Appear = "appear";                 // 元素可解析定位=出现
    public const string Disappear = "disappear";           // 元素解析失败=消失
    public const string PropertyChange = "propertyChange"; // 属性变化：ExpectedValue 空=任意变化；非空=变为期望值
}

/// <summary>条件间逻辑组合。</summary>
public static class TriggerLogic
{
    public const string And = "and";   // 全部满足
    public const string Or = "or";     // 任一满足
}

/// <summary>边沿触发（对组合结果整体；默认上升沿——"从假到真才算"，防持续满足重复触发）。</summary>
public static class TriggerEdges
{
    public const string Rise = "rise";   // 上升沿：假→真
    public const string Fall = "fall";   // 下降沿：真→假
    public const string Both = "both";   // 双沿：真假翻转即触发
}

/// <summary>通用触发器的单个触发条件（字段按 Source 取用——一列多态，Clone 全量拷贝）。</summary>
public sealed class TriggerCondition
{
    public string Source { get; set; } = TriggerSources.Var;

    // ---- 时间源（TriggerSources.Time）----
    public string TimeMode { get; set; } = TriggerTimeModes.Interval;
    public int IntervalMs { get; set; } = 1000;
    public DateTime At { get; set; } = DateTime.Now.AddMinutes(5);

    // ---- 变量源（TriggerSources.Var）----
    public string Expression { get; set; } = "";   // 左值（可 {变量} 引用监控产出）
    public string Op { get; set; } = ConditionOps.Equal;
    public string Threshold { get; set; } = "";    // 右值
    public string CompareMode { get; set; } = CompareModes.Auto; // 项6：比较类型（Auto=旧行为）

    // ---- 元素源（TriggerSources.Element；旧任务兼容保留，编辑器已移除该触发源——批2.5）----
    public string ElementSpec { get; set; } = "";
    public string ElementName { get; set; } = "";
    public string Property { get; set; } = "Value";
    public string Event { get; set; } = TriggerEvents.Appear;
    public string ExpectedValue { get; set; } = "";  // PropertyChange：空=任意变化，非空=变为该值

    // ---- 键盘源（TriggerSources.Key）：快捷键组合文本（"Ctrl+Shift+1"；解析与按下检测单源=KeyboardHotkey）----
    public string KeyCombo { get; set; } = "";

    public TriggerCondition Clone() => new()
    {
        Source = Source, TimeMode = TimeMode, IntervalMs = IntervalMs, At = At,
        Expression = Expression, Op = Op, Threshold = Threshold, CompareMode = CompareMode,
        ElementSpec = ElementSpec, ElementName = ElementName, Property = Property,
        Event = Event, ExpectedValue = ExpectedValue, KeyCombo = KeyCombo,
    };

    /// <summary>单条件短描述（触发器行显示/日志/Summary 用）。</summary>
    public string Summary() => Source switch
    {
        TriggerSources.Time => TimeMode == TriggerTimeModes.Absolute
            ? $"时间≥{At:HH:mm:ss}"
            : $"时间≥{StepNode.FormatDuration(IntervalMs)}",
        TriggerSources.Var => $"{(Expression.Length > 0 ? Expression : "{空}")} {Op} {(Threshold.Length > 0 ? Threshold : "空")}",
        TriggerSources.Key => $"⌨ {KeyCombo}",
        _ => Event switch
        {
            TriggerEvents.Disappear => $"「{ElementName}」消失",
            TriggerEvents.PropertyChange => $"「{ElementName}」.{Property}{(ExpectedValue.Length > 0 ? $"变为 {ExpectedValue}" : "变化")}",
            _ => $"「{ElementName}」出现",
        },
    };
}

/// <summary>通用触发器配置（项4 批2）：条件集在时刻 t 首次满足即触发——本质契约是"条件组合的边沿"，
/// 与旧触发器（单一元素轮询/pixels 帧差）共存；StepNode.GeneralTrigger 非 null 时走本配置执行。</summary>
public sealed class GeneralTriggerSpec
{
    public List<TriggerCondition> Conditions { get; set; } = new();
    /// <summary>条件表达式（20261229 触发器表达式版，用户重设计）：非空=唯一条件源（Conditions 忽略；
    /// 编辑器保存时清空）——符号化组合：{引用} 操作数、== != > >= < <= 包含 不包含 正则匹配 比较、
    /// && || ! ( ) 组合（∩ ∪ 同义 && ||；语法/求值单源=TriggerExpression）。空=旧版结构化条件
    /// （Conditions+Logic+Not，旧任务仍按原样运行，编辑器载入时自动转成表达式文本）。</summary>
    public string Expression { get; set; } = "";
    public string Logic { get; set; } = TriggerLogic.And;
    public bool Not { get; set; } = false;                       // NOT：对组合结果整体取反（旧版条件集用；表达式版用 ! 与括号）
    public string Edge { get; set; } = TriggerEdges.Rise;
    /// <summary>防抖：组合结果须持续成立 N ms 才算有效真（0=立即）。</summary>
    public int HoldMs { get; set; } = 0;
    /// <summary>冷却：触发后 M ms 内不再评估与触发（0=无冷却）。</summary>
    public int CooldownMs { get; set; } = 0;
    /// <summary>超时秒数（0=无限等待；超时该步骤失败）。</summary>
    public int TimeoutSec { get; set; } = 60;
    /// <summary>轮询间隔毫秒。</summary>
    public int PollIntervalMs { get; set; } = 300;

    public GeneralTriggerSpec Clone() => new()
    {
        Conditions = Conditions.ConvertAll(c => c.Clone()),
        Expression = Expression,
        Logic = Logic, Not = Not, Edge = Edge,
        HoldMs = HoldMs, CooldownMs = CooldownMs,
        TimeoutSec = TimeoutSec, PollIntervalMs = PollIntervalMs,
    };

    /// <summary>触发器短描述（步骤树行/日志）：表达式版=表达式截断；旧版=条件以逻辑符相连 + 边沿/防抖注记。</summary>
    public string Summary()
    {
        string conds;
        if (Expression.Length > 0)
        {
            var flat = System.Text.RegularExpressions.Regex.Replace(Expression, @"\s+", " ").Trim();
            conds = flat.Length <= 60 ? flat : flat[..59] + "…";
        }
        else
        {
            conds = string.Join(Logic == TriggerLogic.Or ? " ∨ " : " ∧ ", Conditions.ConvertAll(c => c.Summary()));
            if (Not) conds = $"非({conds})";
        }
        var edge = Edge switch
        {
            TriggerEdges.Fall => "↓",
            TriggerEdges.Both => "↕",
            _ => "↑",
        };
        var extra = HoldMs > 0 ? $" 防抖{StepNode.FormatDuration(HoldMs)}" : "";
        extra += CooldownMs > 0 ? $" 冷却{StepNode.FormatDuration(CooldownMs)}" : "";
        return $"{conds} {edge}{extra}";
    }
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
    /// <summary>各提取规则的存入变量名（与 Extractors 一一对应；2026-12-25 多变量，二改"默认不存"）：
    /// 非空列表=显式模式——非空且合法的名 → 值 i+1 存 {VarNames[i]}，空名 → 该值不存变量（默认态）；
    /// 空列表=旧任务回落旧约定（值1→{VarName}，值N→{VarName.N}），行为零变化。</summary>
    public List<string> VarNames { get; set; } = new();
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
        VarNames = new List<string>(VarNames),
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
    /// <summary>稳定步骤引用号（20261231 用户拍板 C 方案）：配置文本用 {@RefId.Field} 引用本步（如 {@3.Ok}），
    /// 插入/删除/移动步骤不改变原步骤的 RefId，引用天然跟随；0=旧任务未分配（载入/运行前由 StepRefs.EnsureRefIds 补齐）。</summary>
    public int RefId { get; set; }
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
    public ElementTriggerSpec? Trigger { get; set; }     // Kind=trigger（旧触发器：元素属性轮询 / pixels 帧差）
    public GeneralTriggerSpec? GeneralTrigger { get; set; } // Kind=trigger（项4 通用触发器：时间/变量/元素事件组合条件；非 null 时优先于 Trigger）
    public string ScreenshotSpec { get; set; } = "";     // Kind=screenshot 目标元素定位（spec:v2|…|rid=…）
    public string ScreenshotName { get; set; } = "";     // Kind=screenshot 目标元素显示名（配置时快照）
    public string ScreenshotDir { get; set; } = "";      // Kind=screenshot 保存目录（可 {变量}，运行期替换后创建）
    public string ScreenshotFile { get; set; } = "";     // Kind=screenshot 文件名模板（可 {变量}，无扩展名自动补 .png；空=img-时间戳.png）
    public bool ScreenshotFastMode { get; set; } = false; // Kind=screenshot 并行/快速模式：跳过高亮与延时，定位后立即拍（项3：与并行组监控同拍）
    public bool ScreenshotAppendTime { get; set; } = true; // Kind=screenshot 文件名添加时间后缀（默认勾选：自定义名每次运行追加 _时间戳=不覆盖；不勾=固定名重复运行覆盖；文件名留空时强制按时间命名，本项不生效）
    public int ScreenshotBeatEveryN { get; set; } = 1;    // Kind=screenshot 循环内每 N 拍拍一张（1=每拍；≥2=截图频率与采样频率解耦，2026-12-24 方案A2：取帧 ~7ms 地板=144Hz 一帧合成周期，不拖长采样节拍）
    public string NotifyTitle { get; set; } = "";        // Kind=notify 通知标题（空=任务名）
    public string NotifyText { get; set; } = "";         // Kind=notify 通知正文（空=默认：任务名 + 执行进度）
    public int NotifyDurationSec { get; set; } = 3;      // Kind=notify 自动关闭秒数（0=常驻，点一下才关；默认 3 秒）
    public string NotifyLevel { get; set; } = NotifyLevels.Info; // Kind=notify 通知级别（四级颜色：信息蓝/成功绿/失败红/警告橙；旧任务缺省=信息）
    public string PromptMode { get; set; } = PromptModes.Ok;   // Kind=prompt 交互模式（PromptModes）
    public string PromptTitle { get; set; } = "";        // Kind=prompt 弹窗标题（空=任务名）
    public string PromptText { get; set; } = "";         // Kind=prompt 弹窗说明文字
    public string PromptDefault { get; set; } = "";      // Kind=prompt 输入框默认值（text/number 模式）
    public ReadValueSpec? ReadValueTarget { get; set; }  // Kind=readvalue 读值目标（spec+属性）
    public MonitorStepSpec? Monitor { get; set; }        // Kind=monitor 监控采样配置（spec+属性+间隔+时长+提取规则）
    public string VarName { get; set; } = "";            // Kind=readvalue/calc/setvar/prompt 存入的任务变量名（运行期字典）
    public string VarValue { get; set; } = "";           // Kind=setvar 存入的值（字面文本，可引用 {变量}；算术用 calc）
    public string CalcExpression { get; set; } = "";     // Kind=calc 算术表达式，可引用 {变量}
    public string ConditionLeft { get; set; } = "";      // Kind=condition 左值（数值/文本/{变量}；旧版单比较字段，ConditionExpr 非空时忽略）
    public string ConditionOp { get; set; } = ConditionOps.Equal;   // Kind=condition 比较运算符（ConditionOps）
    public string ConditionRight { get; set; } = "";     // Kind=condition 右值（数值/文本/{变量}）
    public string ConditionMode { get; set; } = CompareModes.Auto;  // Kind=condition 比较类型（项6，Auto=旧行为）
    /// <summary>条件表达式（20261230 条件判断表达式版）：非空=唯一条件源（TriggerExpression 语法，与触发器同引擎；
    /// 语义区分=条件判断是 if 结构——执行到此步才判断一次，触发器是 when——在超时时限内轮询判断）。
    /// JSON 可选字段，旧任务缺省=空串 → 走 Left/Op/Right 旧路径，行为零变化。</summary>
    public string ConditionExpr { get; set; } = "";
    public string CondRole { get; set; } = CondRoles.If; // Kind=condition 链角色（if/elseif/else；旧任务缺省=if，行为零变化）
    public Guid TargetStepId { get; set; } = Guid.Empty; // Kind=goto 跳转目标步骤 Id（存 Id 不存名=改名/插步不断链；只允许同层内向后跳）
    public string TargetName { get; set; } = "";         // Kind=goto 目标显示名（配置时快照，仅供树行展示；运行期以 Id 为准）
    public List<StepNode> Children { get; set; } = new(); // loop/trigger/condition 子步骤

    /// <summary>深拷贝（保存任务=对内存树做快照，克隆漏字段=配置静默丢失。
    /// ★ 新增属性必须同步加进此处——这是字段清单与模型定义唯一的就近对照点）。</summary>
    public StepNode Clone() => new()
    {
        Id = Id, RefId = RefId, Kind = Kind, IsEnabled = IsEnabled, Route = Route,
        Action = Action,                       // ActionRecord 不可变使用：录制后不再改写，共享引用安全
        LoopCount = LoopCount, LoopIntervalMs = LoopIntervalMs,
        LoopEndMode = LoopEndMode, LoopDurationMs = LoopDurationMs, LoopDeadline = LoopDeadline,
        DelayMs = DelayMs, TriggerAt = TriggerAt,
        Trigger = Trigger?.Clone(), GeneralTrigger = GeneralTrigger?.Clone(),
        ScreenshotSpec = ScreenshotSpec, ScreenshotName = ScreenshotName,
        ScreenshotDir = ScreenshotDir, ScreenshotFile = ScreenshotFile, ScreenshotFastMode = ScreenshotFastMode,
        ScreenshotAppendTime = ScreenshotAppendTime,
        ScreenshotBeatEveryN = ScreenshotBeatEveryN,
        NotifyTitle = NotifyTitle, NotifyText = NotifyText, NotifyDurationSec = NotifyDurationSec,
        NotifyLevel = NotifyLevel,
        PromptMode = PromptMode, PromptTitle = PromptTitle, PromptText = PromptText, PromptDefault = PromptDefault,
        ReadValueTarget = ReadValueTarget?.Clone(),
        Monitor = Monitor?.Clone(),
        VarName = VarName, VarValue = VarValue, CalcExpression = CalcExpression,
        ConditionLeft = ConditionLeft, ConditionOp = ConditionOp, ConditionRight = ConditionRight,
        ConditionMode = ConditionMode, CondRole = CondRole, ConditionExpr = ConditionExpr,
        TargetStepId = TargetStepId, TargetName = TargetName,
        Children = Children.ConvertAll(c => c.Clone()),
    };

    /// <summary>最近一次运行结果（通知/弹窗步骤的应答与输入；非序列化——运行态不入任务文件）。</summary>
    [JsonIgnore]
    public string RunResult { get; set; } = "";

    /// <summary>UI 显示投影表（RefId → 当前步骤序号）：非序列化。稳定引用存储为 {@RefId.Field}，
    /// 显示/编辑时经此表投影成当前步骤序号 {@3.Ok}（步骤换序后显示自动跟随，数据仍指向原节点）。</summary>
    [JsonIgnore]
    public IReadOnlyDictionary<int, string>? RefDisplayMap { get; set; }

    /// <summary>最近一次执行的变量变化（传入=引用到的旧值 / 传出=被本步改写的新值；项2 查看结果弹窗）。
    /// Runner 在 ExecuteNode 前后各取 VarsSnapshot 比对产出；会话态不入任务文件。</summary>
    [JsonIgnore]
    public List<VarChange>? LastVarChanges { get; set; }

    /// <summary>最近一次执行的数据产物路径（截图 png / 监控 csv·html，项2"打开所在文件夹"；会话态）。</summary>
    [JsonIgnore]
    public List<string> LastArtifacts { get; set; } = new();

    /// <summary>列表显示主文本（TreeView 行）。</summary>
    [JsonIgnore]
    public string DisplayText
    {
        get
        {
            var text = Kind switch
            {
        StepKinds.Loop => LoopEndText() + (LoopIntervalMs > 0 ? $"（每轮间隔 {LoopIntervalMs}ms）" : ""),
        StepKinds.Delay => $"⏱ 延时 {DelayMs}ms",
        StepKinds.Timer => $"⏰ 定时 {TriggerAt:yyyy-MM-dd HH:mm:ss}",
        StepKinds.Trigger => GeneralTrigger is not null
            ? $"⏱ 触发器：{GeneralTrigger.Summary()}（子步骤 {Children.Count} 个）"
            : Trigger is null
            ? "⚗ 触发器（未配置）"
            : Trigger.IsPixels
                ? $"⚗ 触发器（元素·pixels·旧版）：{Brief(Trigger.ElementName)} 动作点邻域变化 ≥{Trigger.PixelsThresholdPct:0.#}%（连续 {Trigger.PixelsDebounce} 次）"
                : $"⚗ 触发器（元素·旧版）：{Brief(Trigger.ElementName)} 的 {Trigger.Property} {CondText(Trigger.Condition)} {(Trigger.Condition == "Changed" ? "" : Trigger.ExpectedValue ?? "")}",
        StepKinds.Screenshot => string.IsNullOrEmpty(ScreenshotSpec)
            ? "📷 截图（未配置）"
            : $"📷 截图 {ScreenshotName}{(ScreenshotFastMode ? "（快速）" : "")}{(ScreenshotBeatEveryN >= 2 ? $"（每 {ScreenshotBeatEveryN} 拍一张）" : "")}",
        StepKinds.Notification => string.IsNullOrEmpty(NotifyText)
            ? $"🔔{LevelMark()} 通知（默认：执行进度）"
            : $"🔔{LevelMark()} 通知 {Brief(NotifyText)}",
        StepKinds.ReadValue => string.IsNullOrEmpty(VarName) ? "📥 读值（未配置）"
            : $"📥 读值 {ReadValueTarget?.ElementName ?? "(元素)"}.{ReadValueTarget?.Property ?? "Value"} → {{{VarName}}}",
        StepKinds.Monitor => Monitor is null || string.IsNullOrEmpty(Monitor.ElementSpec)
            ? "📡 监控采样（未配置）"
            : $"📡 监控采样 {Brief(Monitor.ElementName)} 的 {Monitor.Property} → {{{VarName}}}",
        StepKinds.Parallel => $"⚡ 并行组（{Children.Count} 个子步骤同时执行）",
        StepKinds.Calc => string.IsNullOrEmpty(VarName) ? "🧮 计算（未配置）"
            : $"🧮 计算 {{{VarName}}} = {Brief(CalcExpression, 40)}",
        StepKinds.Condition => ConditionChain.IsContainer(this)
            ? $"🔀 条件结构（{Children.Count} 个分支）"
            : CondRole switch
            {
                // 20261230 if/elseif/else：链尾分支的显示文本（elseif 仍显示条件式，else 无条件式）；链角色按用户拍板用英文关键字显示；
                // 条件式两空=只显示关键字（20261230 追加拍板：不显示悬空的 "if = "）
                CondRoles.ElseIf => $"🔀 elif{CondExprText()}（前面不满足且本条件满足才执行 {Children.Count} 个子步骤）",
                CondRoles.Else => $"🔀 else（前面都不满足才执行 {Children.Count} 个子步骤）",
                _ => $"🔀 if{CondExprText()}（满足才执行 {Children.Count} 个子步骤）",
            },
        StepKinds.ConditionBranch => CondRole switch
        {
            CondRoles.ElseIf => $"🔀 elif{CondExprText()}（前面不满足且本条件满足才执行 {Children.Count} 个子步骤）",
            CondRoles.Else => $"🔀 else（前面都不满足才执行 {Children.Count} 个子步骤）",
            _ => $"🔀 if{CondExprText()}（满足才执行 {Children.Count} 个子步骤）",
        },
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
        StepKinds.Break => "⏭ 退出循环（break：终止最近外层 循环/触发器 等待）",
        StepKinds.Continue => "↪ 进入下一轮（continue：跳过本轮剩余子步骤）",
        StepKinds.StopTask => "⏹ 停止任务（终止整个任务，按正常完成记账）",
        StepKinds.Goto => TargetStepId == Guid.Empty ? "⤳ 步骤跳转（未配置）"
            : $"⤳ 跳转到「{Brief(TargetName, 30)}」（从该步继续执行）",
        _ => Action is null ? "(空动作)" : $"{Action.PatternName}.{Action.MethodName} {Brief(Action.ElementName)}",
            };
            return ProjectDisplayRefs(text);
        }
    }

    /// <summary>元素名压成单行并截断：UIA 的 Name 可能是整篇文档（带成百上千个换行），
    /// 直接拼进 TreeView 行会把行高撑到几千像素、整窗布局变形。</summary>
    private static string Brief(string? text, int max = 60)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var s = System.Text.RegularExpressions.Regex.Replace(text, @"[\r\n\t]+", " ");
        s = System.Text.RegularExpressions.Regex.Replace(s, @" {2,}", " ").Trim();
        return s.Length <= max ? s : string.Concat(s.AsSpan(0, max - 1), "…");
    }

    /// <summary>条件链行显示文本：表达式非空=" 表达式"（20261230 表达式版）；否则旧字段=" 左 op 右"；
    /// 两空=空串（不显示悬空的 "if = "）。</summary>
    private string CondExprText()
        => ConditionExpr.Length > 0 ? $" {Brief(ConditionExpr, 40)}"
        : string.IsNullOrEmpty(ConditionLeft) && string.IsNullOrEmpty(ConditionRight)
            ? ""
            : $" {Brief(ConditionLeft, 30)} {ConditionOp} {Brief(ConditionRight, 30)}";

    /// <summary>通知级别标记（树行/通知弹窗文案；信息=无标记，其余=【中文】角标；未知值回落信息）。</summary>
    private string LevelMark() => NotifyLevel switch
    {
        NotifyLevels.Success => "【成功】",
        NotifyLevels.Fail => "【失败】",
        NotifyLevels.Warn => "【警告】",
        _ => "",
    };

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
    public string DetailText
    {
        get
        {
            var text = Kind == StepKinds.Action
        // 灰字列带路线名（spec v3 契约：structure/pixels 一眼可辨）
        ? $"[{Routes.DisplayName(Route)}] " + (Action?.Result
            ?? (Action?.Parameters is { Length: > 0 } ? string.Join(", ", Action.Parameters) : ""))
        : Kind == StepKinds.Trigger && GeneralTrigger is not null
            ? RunOr($"超时 {GeneralTrigger.TimeoutSec}s，轮询 {GeneralTrigger.PollIntervalMs}ms，子步骤 {Children.Count} 个")
            : Kind == StepKinds.Trigger && Trigger is not null
            ? RunOr($"超时 {Trigger.TimeoutSec}s" + (Children.Count > 0 ? $"，子步骤 {Children.Count} 个" : "（纯等待点）"))
            : Kind == StepKinds.Loop ? RunOr($"子步骤 {Children.Count} 个")
            : Kind == StepKinds.Screenshot ? RunOr($"保存目录 {ScreenshotDir}")
            : Kind is StepKinds.Notification or StepKinds.Prompt ? RunResult
            : Kind == StepKinds.Condition ? RunOr(ConditionChain.IsContainer(this)
                ? $"包含 {Children.Count} 个分支（if/elif/else；执行到才判断一次）"
                : $"子步骤 {Children.Count} 个（不满足=整段跳过）")
            : Kind == StepKinds.ConditionBranch ? RunOr(CondRole == CondRoles.Else
                ? $"兜底分支，子步骤 {Children.Count} 个"
                : $"子步骤 {Children.Count} 个（不满足=顺延下一分支）")
            : Kind == StepKinds.SetVar ? RunOr($"存入变量 {{{VarName}}}")
            : Kind == StepKinds.Calc ? RunOr($"表达式：{CalcExpression}")
            : Kind == StepKinds.ReadValue ? RunOr($"存入变量 {{{VarName}}}")
            : Kind == StepKinds.Monitor ? RunOr(MonitorConfigText)
            : Kind == StepKinds.Parallel ? RunOr($"子步骤 {Children.Count} 个（同时执行，全部结束才继续）")
            : Kind is StepKinds.Delay or StepKinds.Timer
                or StepKinds.Break or StepKinds.Continue or StepKinds.StopTask ? RunResult : "";
            return ProjectDisplayRefs(text);
        }
    }

    /// <summary>UI 显示投影：把存储的稳定引用 {@RefId.Field} 显示成当前步骤序号 {@path.Field}（不改存储数据）。</summary>
    private string ProjectDisplayRefs(string text)
        => RefDisplayMap is { Count: > 0 } map && !string.IsNullOrEmpty(text) && text.Contains('{')
            ? StepRefs.ProjectTextForDisplay(text, map)
            : text;

    /// <summary>RunResult 非空=跑过 → 显示真实结果；空=没跑过 → 配置提示。</summary>
    private string RunOr(string fallback) => RunResult.Length > 0 ? RunResult : fallback;

    /// <summary>监控步未运行时的配置提示（随存入变量形态分三态）：显式模式列非空变量名（默认不存——
    /// 全空名=未存变量）；旧任务（VarNames 空）回落 {基础名}。</summary>
    private string MonitorConfigText => Monitor is null ? "未配置"
        : Monitor.VarNames.Count > 0
            ? Monitor.VarNames.Any(n => !string.IsNullOrWhiteSpace(n))
                ? $"存入 {string.Join("、", Monitor.VarNames.Where(n => !string.IsNullOrWhiteSpace(n))
                    .Select(n => $"{{{n.Trim()}}}"))}（提取规则 {Monitor.Extractors.Count} 条）"
                : $"未存变量（提取规则 {Monitor.Extractors.Count} 条）"
            : $"存入变量 {{{VarName}}}（提取规则 {Monitor.Extractors.Count} 条）";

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

    /// <summary>时间变量的时间戳格式（20261231 用户需求）：默认完整年月日时分秒毫秒
    /// "YYYY-MM-DD hh:mm:ss.SSS"；仅 Type=time 时生效，引用该变量时按运行此刻的 DateTime.Now 格式化取值。</summary>
    public string TimeFormat { get; set; } = VarTypes.DefaultTimeFormat;
}

/// <summary>变量类型常量与校验（值仍以字符串存储，类型约束写入格式）。</summary>
public static class VarTypes
{
    public const string Text = "string";
    public const string Number = "number";
    public const string Bool = "bool";
    public const string Time = "time";

    public const string DefaultTimeFormat = "YYYY-MM-DD hh:mm:ss.SSS";

    /// <summary>类型中文名（UI 显示/报错文案）。</summary>
    public static string DisplayName(string type) => type switch
    {
        Number => "数值", Bool => "布尔", Time => "时间", _ => "字符串",
    };

    /// <summary>校验 value 是否符合声明类型：null=合法；否则错误说明（如"须为数值（如 42、-1.5）"）。
    /// 时间类型不校验初值（其值是运行期动态时钟，由 TimeFormat 决定格式）。</summary>
    public static string? Validate(string type, string value) => type switch
    {
        Number => double.TryParse(value, System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out _)
                ? null : "须为数值（如 42、-1.5）",
        Bool => bool.TryParse(value, out _) ? null : "须为 True/False",
        _ => null, // 字符串=任意文本；时间=运行期时钟
    };

    /// <summary>校验时间戳格式：null=合法；否则错误说明（仅要求非空，未知字符按字面量保留）。</summary>
    public static string? ValidateTimeFormat(string? format)
        => string.IsNullOrWhiteSpace(format) ? "时间戳格式不能为空（默认 YYYY-MM-DD hh:mm:ss.SSS）" : null;

    /// <summary>按时间戳格式格式化给定时间（20261231 时间变量）：支持
    /// YYYY/yyyy=四位年，YY/yy=两位年，MM/M=月，DD/dd/D/d=日，hh/HH/H/h=时（24 小时制），
    /// mm/m=分，ss/s=秒，SSS/fff=毫秒；其余字符按字面量原样保留（如 - : 空格 T）。
    /// format 为空=默认完整格式 YYYY-MM-DD hh:mm:ss.SSS。</summary>
    public static string FormatTime(DateTime time, string? format)
    {
        var fmt = string.IsNullOrWhiteSpace(format) ? DefaultTimeFormat : format;
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        var sb = new System.Text.StringBuilder(fmt.Length + 8);
        var i = 0;
        while (i < fmt.Length)
        {
            string? token = null;
            string replacement = "";
            foreach (var (tok, val) in new[]
            {
                ("YYYY", time.Year.ToString("D4", inv)), ("yyyy", time.Year.ToString("D4", inv)),
                ("YY", (time.Year % 100).ToString("D2", inv)), ("yy", (time.Year % 100).ToString("D2", inv)),
                ("SSS", time.Millisecond.ToString("D3", inv)), ("fff", time.Millisecond.ToString("D3", inv)),
                ("MM", time.Month.ToString("D2", inv)), ("DD", time.Day.ToString("D2", inv)),
                ("dd", time.Day.ToString("D2", inv)), ("HH", time.Hour.ToString("D2", inv)),
                ("hh", time.Hour.ToString("D2", inv)), ("mm", time.Minute.ToString("D2", inv)),
                ("ss", time.Second.ToString("D2", inv)),
                ("M", time.Month.ToString(inv)), ("D", time.Day.ToString(inv)), ("d", time.Day.ToString(inv)),
                ("H", time.Hour.ToString(inv)), ("h", time.Hour.ToString(inv)),
                ("m", time.Minute.ToString(inv)), ("s", time.Second.ToString(inv)),
            })
            {
                if (string.CompareOrdinal(fmt, i, tok, 0, tok.Length) == 0)
                {
                    token = tok;
                    replacement = val;
                    break;
                }
            }
            if (token is not null)
            {
                sb.Append(replacement);
                i += token.Length;
            }
            else
            {
                sb.Append(fmt[i]);
                i++;
            }
        }
        return sb.ToString();
    }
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
    /// <summary>失败模式（20261230 拍板）：false=失败截止运行（默认，任一步骤失败即中止任务）；
    /// true=失败继续运行（失败步骤记账后跳过，继续跑后面的步骤；任务结束若仍有失败记 Final=失败）。
    /// 旧任务 JSON 缺字段=false=零变化。</summary>
    public bool FailureContinue { get; set; } = false;

    public string ToJson() => JsonSerializer.Serialize(this, JsonOpts);

    /// <summary>任务内容快照（仅 Name+Variables+Steps，"（未保存）"脏检查的比对基准）。
    /// 刻意不含 Id/时间戳/Mode——落盘元数据变化不代表脚本内容变化；步骤传编辑中的列表而非
    /// Steps 属性（面板保存前编辑的是独立 _steps，保存后才回写 Steps）。</summary>
    public static string SnapshotForDirtyCheck(string name, IReadOnlyList<TaskVariable> variables, IReadOnlyList<StepNode> steps) =>
        JsonSerializer.Serialize(new { name, variables, steps }, JsonOpts);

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
