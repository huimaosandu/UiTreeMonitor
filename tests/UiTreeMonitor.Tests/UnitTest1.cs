using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using UiTreeMonitor.Core;
using UiTreeMonitor.Core.Filters;
using UiTreeMonitor.Core.Models;
using UiTreeMonitor.Core.Tasks;
using UiTreeMonitor.Core.Uia;
using Xunit;

namespace UiTreeMonitor.Tests;

public class FilterTests
{
    private static ElementNode MakeNode(int id, string name, string ctrlType = "Text")
        => new()
        {
            Id = id, ParentId = 0, Name = name, ControlType = ctrlType,
            AutomationId = "", ClassName = "", ProcessId = 123,
        };

    private static TreeSnapshot TreeWith(params ElementNode[] nodes)
    {
        var dict = new Dictionary<int, ElementNode>();
        foreach (var n in nodes) dict[n.Id] = n;
        return new TreeSnapshot { RootId = nodes.Length > 0 ? nodes[0].Id : 0, Nodes = dict };
    }

    [Fact]
    public void FilterTree_SimpleMatch_ReturnsMatched()
    {
        var node = MakeNode(1, "温度计");
        var tree = TreeWith(node);

        var rule = new FilterRule { Property = "Name", Pattern = "温度" };
        var set = new FilterSet { Rules = new[] { rule }, IsAnd = true };

        var matches = set.FilterTree(tree);
        Assert.Contains(1, matches);
    }

    [Fact]
    public void FilterTree_RegexWithGroup_ExtractsValue()
    {
        var node = MakeNode(1, "温度计");
        node = node with { Value = "25.3" };
        var tree = TreeWith(node);

        var rule = new FilterRule { Property = "Name", Pattern = "温度(?<值>\\d+)", IsExtract = true, ExtractGroup = "值" };
        var set = new FilterSet { Rules = new[] { rule }, IsAnd = true };

        var matches = set.FilterTree(tree);
        Assert.Contains(1, matches);
    }

    [Fact]
    public void FilterTree_NoMatch_ReturnsEmpty()
    {
        var node = MakeNode(1, "按钮A", "Button");
        var tree = TreeWith(node);

        var rule = new FilterRule { Property = "Name", Pattern = "温度" };
        var set = new FilterSet { Rules = new[] { rule }, IsAnd = true };

        Assert.Empty(set.FilterTree(tree));
    }
}

public class TriggerTests
{
    [Fact]
    public void Immediate_AlwaysFires()
    {
        var trigger = TriggerRuntimeFactory.Create(new ImmediateTriggerSpec());
        var ctx = new TriggerContext { Now = DateTime.Now, LastValues = new Dictionary<string, string?>() };
        Assert.True(trigger.ShouldFire(ctx));
    }

    [Fact]
    public void Schedule_FirstFire_Immediate()
    {
        var trigger = TriggerRuntimeFactory.Create(new ScheduleTriggerSpec { RepeatIntervalMs = 1000 });
        var ctx = new TriggerContext { Now = DateTime.Now, LastValues = new Dictionary<string, string?>() };
        Assert.True(trigger.ShouldFire(ctx)); // 首次立即
    }

    [Fact]
    public void ValueChange_NoLastValue_Fires()
    {
        var trigger = TriggerRuntimeFactory.Create(new ValueChangeTriggerSpec { Property = "Value" });
        var ctx = new TriggerContext { Now = DateTime.Now, LastValues = new Dictionary<string, string?>() };
        Assert.True(trigger.ShouldFire(ctx)); // 首次无基线 → 触发
    }

    [Fact]
    public void Threshold_Reached_Fires()
    {
        var trigger = TriggerRuntimeFactory.Create(
            new ThresholdTriggerSpec { Property = "Value", Threshold = 100, Op = ComparisonOp.GreaterOrEqual });
        var ctx = new TriggerContext
        {
            Now = DateTime.Now,
            LastValues = new Dictionary<string, string?> { ["Value"] = "150" },
        };
        Assert.True(trigger.ShouldFire(ctx));
    }

    [Fact]
    public void Threshold_NotReached_DoesNotFire()
    {
        var trigger = TriggerRuntimeFactory.Create(
            new ThresholdTriggerSpec { Property = "Value", Threshold = 100, Op = ComparisonOp.GreaterOrEqual });
        var ctx = new TriggerContext
        {
            Now = DateTime.Now,
            LastValues = new Dictionary<string, string?> { ["Value"] = "50" },
        };
        Assert.False(trigger.ShouldFire(ctx));
    }
}

public class TimeBoxTests
{
    [Fact]
    public void Duration_NotExpired()
    {
        var spec = new TimeBoxSpec { Boxes = new[] { new DurationTimeBoxSpec { Seconds = 60 } } };
        var rt = new TimeBoxRuntime(spec);
        Assert.False(rt.IsExpired(DateTime.Now.AddSeconds(10)));
    }

    [Fact]
    public void Duration_Expired_AfterElapsed()
    {
        var spec = new TimeBoxSpec { Boxes = new[] { new DurationTimeBoxSpec { Seconds = 2 } } };
        var rt = new TimeBoxRuntime(spec);
        Assert.True(rt.IsExpired(DateTime.Now.AddSeconds(5)));
    }
}

public class TargetResolverTests
{
    [Fact]
    public void Resolve_InvalidHandle_ReturnsNull()
    {
        var target = new MonitorTarget { Kind = TargetKind.WindowHandle, Value = "0xDEADBEEF" };
        var result = TargetResolver.Resolve(target);
        Assert.Null(result);
    }
}

public class ElementNodeTests
{
    private static ElementNode NodeWithPattern(params (string Pat, string Prop, string Val)[] entries)
    {
        var pats = new List<PatternData>();
        foreach (var g in entries.GroupBy(e => e.Pat))
            pats.Add(new PatternData(g.Key, g.First().Val,
                g.Select(e => new PatternPropData(e.Prop, e.Val)).ToList()));
        return new() { Id = 1, PatternDataList = pats };
    }

    [Fact]
    public void GetProperty_DottedPatternPath_ReturnsValue()
    {
        var node = NodeWithPattern(("ValuePattern", "Value", "hello"));
        Assert.Equal("hello", node.GetProperty("ValuePattern.Value"));
    }

    [Fact]
    public void GetProperty_DottedPath_Unknown_ReturnsNull()
    {
        var node = NodeWithPattern(("ValuePattern", "Value", "hello"));
        Assert.Null(node.GetProperty("TogglePattern.ToggleState"));
    }

    [Fact]
    public void GetProperty_PlainName_StillWorks()
    {
        var node = new ElementNode { Id = 1, Name = "温度计", ControlType = "Text" };
        Assert.Equal("温度计", node.GetProperty("Name"));
        Assert.Equal("Text", node.GetProperty("ControlType"));
    }
}

public class ValueExtractorTests
{
    [Fact]
    public void CompileMarkedSample_ValueWithQuotes_ExtractsNumber()
    {
        // 用户场景：示例 Value = "@@614.466@@"（标记 @@）→ 锚点正则 → 对实际值提取 614.466
        var rule = UiTreeMonitor.Core.Filters.ValueExtractor.CompileFromMarkedSample(
            "Value = \"@@614.466@@\"", "@@");
        Assert.NotNull(rule);
        Assert.Equal("614.466",
            UiTreeMonitor.Core.Filters.ValueExtractor.ExtractOne("Value = \"614.466\"", rule!));
    }

    [Fact]
    public void CompileMarkedSample_NoSuffix_AnchorsByPrefixOnly()
    {
        // 第二个标记在结尾（后缀为空）：仅前缀锚定，贪婪取前缀后的全部内容
        var rule = UiTreeMonitor.Core.Filters.ValueExtractor.CompileFromMarkedSample("Temp: @@42@@", "@@");
        Assert.NotNull(rule);
        Assert.Equal("99.5", UiTreeMonitor.Core.Filters.ValueExtractor.ExtractOne("Temp: 99.5", rule!));
    }

    [Fact]
    public void CompileMarkedSample_UnpairedMarker_ReturnsNull()
    {
        Assert.Null(UiTreeMonitor.Core.Filters.ValueExtractor.CompileFromMarkedSample("Value = \"@@614.466\"", "@@"));
        Assert.Null(UiTreeMonitor.Core.Filters.ValueExtractor.CompileFromMarkedSample("no marker here", "@@"));
    }

    [Fact]
    public void CompileMarkedSample_CustomMarker_Works()
    {
        // 设置里自定义截取字符（如 ##）：示例 Value = "##614.466##"
        var rule = UiTreeMonitor.Core.Filters.ValueExtractor.CompileFromMarkedSample(
            "Value = \"##614.466##\"", "##");
        Assert.NotNull(rule);
        Assert.Equal("614.466",
            UiTreeMonitor.Core.Filters.ValueExtractor.ExtractOne("Value = \"614.466\"", rule!));
    }

    [Fact]
    public void CompileMarkedSample_SpecialCharsInPrefix_Escaped()
    {
        // 前缀含正则元字符（括号、点、百分号）时必须按字面匹配，对实际值提取其后的数值
        var rule = UiTreeMonitor.Core.Filters.ValueExtractor.CompileFromMarkedSample(
            @"CPU(%) = @@91.2@@ perc", "@@");
        Assert.NotNull(rule);
        Assert.Equal("55.0",
            UiTreeMonitor.Core.Filters.ValueExtractor.ExtractOne(@"CPU(%) = 55.0 perc", rule!));
    }

    [Fact]
    public void CompileMarkedSample_DigitSuffixFuzzy_ExtractsIntegerPart()
    {
        // 需求2：示例 Value = "@@603@@.561"（只圈整数部分）——后缀 .561 的数字是占位，
        // 实际值小数变化（605.123）时仍匹配 → 提取 605（数字可被图表识别）
        var rule = UiTreeMonitor.Core.Filters.ValueExtractor.CompileFromMarkedSample(
            "Value = \"@@603@@.561\"", "@@");
        Assert.NotNull(rule);
        Assert.Equal("605",
            UiTreeMonitor.Core.Filters.ValueExtractor.ExtractOne("Value = \"605.123\"", rule!));
    }

    [Fact]
    public void CompileMarkedSample_DigitLeadingSuffix_CapturesAtLeastOneChar()
    {
        // 标记夹在任意位置都要能提取：Value = "@@6@@01.582"——后缀锚点以数字开头
        // （模糊化后 \d+\.\d+ 起头），捕获组必须至少占 1 字符，否则非贪婪退化匹配空串。
        // 对实际值 601.582 → 提取 6（数值）
        var rule = UiTreeMonitor.Core.Filters.ValueExtractor.CompileFromMarkedSample(
            "Value = \"@@6@@01.582\"", "@@");
        Assert.NotNull(rule);
        Assert.Equal("6",
            UiTreeMonitor.Core.Filters.ValueExtractor.ExtractOne("Value = \"601.582\"", rule!));
    }

    [Fact]
    public void CompileMarkedSample_DigitDigitBoundary_TakesMarkedLength()
    {
        // 数字对数字交界按示例圈住的位数取：Value = "@@66@@3.631"——捕获 66（2位）以数字结尾、
        // 后缀 3.631 以数字开头（两侧都模糊成 \d+，边界不确定）→ 以圈住字符数为下限取最短
        // → 对实际值 663.631 提取 66（不是 6 也不是 60）
        var rule = UiTreeMonitor.Core.Filters.ValueExtractor.CompileFromMarkedSample(
            "Value = \"@@66@@3.631\"", "@@");
        Assert.NotNull(rule);
        Assert.Equal("66",
            UiTreeMonitor.Core.Filters.ValueExtractor.ExtractOne("Value = \"663.631\"", rule!));
    }

    [Fact]
    public void CompileMarkedSample_TextCapture_StillCollected()
    {
        // 需求3：圈住文本（Value ）也要能提取采集；后缀 ="603.561" 数字模糊后照常匹配实际值
        var rule = UiTreeMonitor.Core.Filters.ValueExtractor.CompileFromMarkedSample(
            "Value = \"@@Value @@=\"603.561\"", "@@");
        Assert.NotNull(rule);
        Assert.Equal("Value ",
            UiTreeMonitor.Core.Filters.ValueExtractor.ExtractOne("Value = \"Value =\"605.123\"", rule!));
    }

    [Fact]
    public void NoRules_ReturnsRawValue()
    {
        var result = UiTreeMonitor.Core.Filters.ValueExtractor.ExtractAll("612.872", Array.Empty<string>());
        Assert.Single(result);
        Assert.Equal("612.872", result[0]);
    }

    [Fact]
    public void RegexRule_TakesFirstCaptureGroup()
    {
        Assert.Equal("614.466",
            UiTreeMonitor.Core.Filters.ValueExtractor.ExtractOne("Value = \"614.466\"", @"re:(\d+\.\d+)"));
    }

    [Fact]
    public void RegexRule_NoMatch_ReturnsEmpty()
    {
        Assert.Equal("", UiTreeMonitor.Core.Filters.ValueExtractor.ExtractOne("abc", @"re:(\d+)"));
    }

    [Fact]
    public void MultipleRules_ProduceOrderedValues()
    {
        // 值1：锚点提取（编译自标记示例）；值2：正则。顺序=规则顺序
        var rule1 = UiTreeMonitor.Core.Filters.ValueExtractor.CompileFromMarkedSample("x @@42@@ y", "@@");
        var rules = new[] { rule1!, @"re:(\d+)" };
        var result = UiTreeMonitor.Core.Filters.ValueExtractor.ExtractAll("x 7 y", rules);
        Assert.Equal(2, result.Count);
        Assert.Equal("7", result[0]);    // 值1：前缀 "x " 与后缀 " y" 之间的内容
        Assert.Equal("7", result[1]);    // 值2：正则第一捕获组
    }

    [Fact]
    public void InvalidRegex_ReturnsEmpty_NotThrow()
    {
        Assert.Equal("", UiTreeMonitor.Core.Filters.ValueExtractor.ExtractOne("any", "re:(["));
    }
}

public class ScheduleTriggerRhythmTests
{
    // ScheduleTriggerRuntime 首次用 TaskStartedAt 作起点（MonitorTask 同款），测试里必须设置
    private static TriggerContext Ctx(DateTime now) => new() { Now = now, TaskStartedAt = now };

    [Fact]
    public void Schedule_Repeat_FiresImmediatelyThenByInterval()
    {
        var start = new DateTime(2026, 10, 29, 11, 0, 0);
        var trigger = TriggerRuntimeFactory.Create(new ScheduleTriggerSpec { RepeatIntervalMs = 500 });

        Assert.True(trigger.ShouldFire(Ctx(start)));                   // 首采立即
        Assert.False(trigger.ShouldFire(Ctx(start.AddMilliseconds(200)))); // 间隔内不触发
        Assert.True(trigger.ShouldFire(Ctx(start.AddMilliseconds(500))));  // 到期再触发
        Assert.False(trigger.ShouldFire(Ctx(start.AddMilliseconds(700))));
        Assert.True(trigger.ShouldFire(Ctx(start.AddMilliseconds(1000))));
    }

    [Fact]
    public void Immediate_FiresOnlyOnce()
    {
        // 固化行为认知：Immediate 只触发一次——监控任务要用 ScheduleTriggerSpec 才能持续采集
        var trigger = TriggerRuntimeFactory.Create(new ImmediateTriggerSpec());
        var ctx = Ctx(DateTime.Now);
        Assert.True(trigger.ShouldFire(ctx));
        Assert.False(trigger.ShouldFire(ctx));
        Assert.False(trigger.ShouldFire(ctx));
    }
}

public class ElementMatcherTests
{
    // 复现用户场景：Text 元素的 Name 就是被监控的变化值（实时数值文本）
    private static readonly ElementNode MenuNode = new() { Id = 1, Name = "系统", ControlType = "MenuItem" };
    private static readonly ElementNode ValueNode = new() { Id = 2, Name = "677.941", ControlType = "Text" };
    private static readonly ElementNode OtherTextNode = new() { Id = 3, Name = "标题", ControlType = "Text" };

    private static TreeSnapshot TreeOf(params ElementNode[] nodes)
    {
        var dict = new Dictionary<int, ElementNode>();
        var order = new List<int>();
        foreach (var n in nodes) { dict[n.Id] = n; order.Add(n.Id); }
        return new TreeSnapshot { RootId = nodes.Length > 0 ? nodes[0].Id : -1, Nodes = dict, Order = order };
    }

    private static TreeSnapshot Nodes => TreeOf(MenuNode, ValueNode, OtherTextNode);

    [Fact]
    public void ExactMatch_WhenNameStillCurrent_Level1()
    {
        // 无结构路径：Name 快照仍有效时精确属性命中（级别1）
        var (node, level) = ElementMatcher.FindNode(Nodes, null, "677.941", null, "Text");
        Assert.NotNull(node);
        Assert.Equal(2, node!.Id);
        Assert.Equal(1, level);
    }

    [Fact]
    public void NameChanged_NoPathNoFallback_ReturnsNull()
    {
        // 创建任务时 Name="0.185013"，运行时元素 Name 已变成 "677.941"：
        // 无结构路径时精确匹配失败 → 不放宽兜底（取错节点比漏采更糟）→ 返回 null 跳过本轮
        // Name 变化场景由结构路径覆盖（见 ElementPathTests）
        var (node, level) = ElementMatcher.FindNode(Nodes, null, "0.185013", null, "Text");
        Assert.Null(node);
        Assert.Equal(-1, level);
    }

    [Fact]
    public void TypeOnlyMatch_NoFallback_ReturnsNull()
    {
        // Type 对但 Name/AutoId 不匹配：不做"仅 ControlType"兜底（曾导致定位到非目标 Text）
        var (node, _) = ElementMatcher.FindNode(Nodes, null, "不存在的名字", "不存在的AutoId", "Text");
        Assert.Null(node);
    }

    [Fact]
    public void NoMatchAtAll_ReturnsNull()
    {
        var (node, level) = ElementMatcher.FindNode(Nodes, null, "名字", null, "Button");
        Assert.Null(node);
        Assert.Equal(-1, level);
    }
}

/// <summary>结构索引路径定位：唯一锁定（值变化 / AutomationId 缺失或重复 / 同级同类型多元素场景）。</summary>
public class ElementPathTests
{
    // 复现用户不稳定场景：同窗口多个 Text、无 AutomationId——属性降级无法区分，结构路径唯一锁定
    // 树形：Window(1) ├─ Text(2) "状态文本"
    //                  └─ Text(3) "0.185013" └─ Text(4) "677.941"（被监控的实时数值）
    private static TreeSnapshot BuildSampleTree() => new()
    {
        RootId = 1,
        Nodes = new Dictionary<int, ElementNode>
        {
            [1] = new() { Id = 1, ParentId = -1, ControlType = "Window", Children = new[] { 2, 3 } },
            [2] = new() { Id = 2, ParentId = 1, ControlType = "Text", Name = "状态文本" },
            [3] = new() { Id = 3, ParentId = 1, ControlType = "Text", Name = "0.185013", Children = new[] { 4 } },
            [4] = new() { Id = 4, ParentId = 3, ControlType = "Text", Name = "677.941" },
        },
        Order = new[] { 1, 2, 3, 4 },
    };

    [Fact]
    public void BuildPath_ComputesChildIndexes()
    {
        var tree = BuildSampleTree();
        Assert.Equal("", ElementMatcher.BuildPath(tree, 1));    // 根 → 空路径
        Assert.Equal("0", ElementMatcher.BuildPath(tree, 2));   // 根的第 0 个子
        Assert.Equal("1/0", ElementMatcher.BuildPath(tree, 4)); // 根第 1 子的第 0 子
        Assert.Null(ElementMatcher.BuildPath(tree, 99));        // 不在树内
    }

    [Fact]
    public void FindByPath_ResolvesSameNode()
    {
        var node = ElementMatcher.FindByPath(BuildSampleTree(), "1/0");
        Assert.NotNull(node);
        Assert.Equal(4, node!.Id);
    }

    [Fact]
    public void FindByPath_OutOfRangeOrInvalid_ReturnsNull()
    {
        var tree = BuildSampleTree();
        Assert.Null(ElementMatcher.FindByPath(tree, "9"));   // 子索引越界
        Assert.Null(ElementMatcher.FindByPath(tree, "1/9")); // 深层越界
        Assert.Null(ElementMatcher.FindByPath(tree, "x/y")); // 非数字段
        Assert.Null(ElementMatcher.FindByPath(tree, null));  // 未配置
    }

    [Fact]
    public void FindNode_Tree_PathTakesPriorityOverAttr_Level0()
    {
        // 多个 Text 且无 AutomationId：属性匹配只能取第一个；路径直接锁定 4 号节点
        var (node, level) = ElementMatcher.FindNode(BuildSampleTree(), "1/0", "0.185013", null, "Text");
        Assert.NotNull(node);
        Assert.Equal(4, node!.Id);
        Assert.Equal(0, level);
    }

    [Fact]
    public void FindNode_Tree_ValueChanged_PathStillLocksSameNode()
    {
        // 被监控的 Name 持续变化（677.941 → 888.888 → …）：路径定位不受任何影响，无需属性降级
        var tree = BuildSampleTree();
        var nodes = new Dictionary<int, ElementNode>(tree.Nodes) { [4] = tree.Nodes[4] with { Name = "888.888" } };
        var changed = new TreeSnapshot { RootId = 1, Nodes = nodes, Order = tree.Order };
        var (node, level) = ElementMatcher.FindNode(changed, "1/0", "677.941", null, "Text");
        Assert.NotNull(node);
        Assert.Equal(4, node!.Id); // 仍是创建任务时锁定的同一节点
        Assert.Equal(0, level);
    }

    [Fact]
    public void FindNode_Tree_PathInvalid_FallsBackToAttr()
    {
        // 结构变化（子索引越界）→ 降级为精确属性匹配（Name+AutoId+Type 全条件命中 → 级别1）
        var (node, level) = ElementMatcher.FindNode(BuildSampleTree(), "5", "状态文本", null, "Text");
        Assert.NotNull(node);
        Assert.Equal(2, node!.Id);
        Assert.Equal(1, level);
    }

    [Fact]
    public void FindByRect_MatchesNodeWithSameRectAndType()
    {
        // 悬停/烧杯捕获场景：屏幕矩形 "L,T,R,B"（UIA 同源物理像素）+ ControlType 相等 → 唯一命中
        // Name 是实时变化值（树快照时 Name 可能已不同）不影响矩形定位
        var tree = BuildSampleTree();
        var changed = new Dictionary<int, ElementNode>(tree.Nodes)
        {
            [4] = tree.Nodes[4] with { Name = "888.888", BoundingRectangle = "10,20,110,60" },
        };
        var t2 = new TreeSnapshot { RootId = 1, Nodes = changed, Order = tree.Order };

        var node = ElementMatcher.FindByRect(t2, "10,20,110,60", "Text");
        Assert.NotNull(node);
        Assert.Equal(4, node!.Id);

        // 矩形对但 Type 不对 → 不命中（防巧合）；矩形为空 → 不命中
        Assert.Null(ElementMatcher.FindByRect(t2, "10,20,110,60", "Button"));
        Assert.Null(ElementMatcher.FindByRect(t2, null, "Text"));
        Assert.Null(ElementMatcher.FindByRect(t2, "99,99,199,99", "Text"));
    }
}

/// <summary>同步采集组：MonitorTask 外部驱动模式（严格同刻时间戳、结构路径定位、状态流转、停止条件）。</summary>
public class SyncGroupExternalModeTests
{
    private static MonitorTaskConfig MakeConfig(string name, string elemName = "677.941",
        IStopConditionSpec? stop = null, string? elemPath = null) => new()
    {
        Name = name,
        Target = new MonitorTarget
        {
            Kind = TargetKind.WindowHandle, Value = "0x1",
            ElementName = elemName, ElementControlType = "Text",
            ElementPath = elemPath,
        },
        Properties = new[] { "Name" },
        Filter = new FilterSet(),
        Timer = new TimerSpec { IntervalMs = 500 },
        StopCondition = stop ?? new NeverStopSpec(),
    };

    // SelectMonitoredValues 按 tree.Order 前序遍历，快照必须带 Order；节点 2 的结构路径 = "0"
    private static TreeSnapshot TreeWith(params ElementNode[] nodes)
    {
        var dict = new Dictionary<int, ElementNode>();
        var order = new List<int>();
        foreach (var n in nodes) { dict[n.Id] = n; order.Add(n.Id); }
        return new TreeSnapshot { RootId = nodes.Length > 0 ? nodes[0].Id : -1, Nodes = dict, Order = order };
    }

    private static TreeSnapshot ValueTree(string name) => TreeWith(
        new ElementNode { Id = 1, ParentId = -1, Name = "根", ControlType = "Window", Children = new[] { 2 } },
        new ElementNode { Id = 2, ParentId = 1, Name = name, ControlType = "Text" });

    [Fact]
    public void RecordExternalSample_TwoTasks_SameTick_ExactSameTimestamp()
    {
        // 核心承诺：同一轮 tick 推给多个任务，各任务记录的 Timestamp 严格等于 tickAt。
        // 任务A 靠精确属性命中；任务B 的 Name 快照（888.888）已过期——靠结构路径 "0" 锁定同一节点
        var t1 = new MonitorTask(MakeConfig("任务A"));
        var t2 = new MonitorTask(MakeConfig("任务B", elemName: "888.888", elemPath: "0"));
        t1.ExternallyDriven = true; t1.StartExternal();
        t2.ExternallyDriven = true; t2.StartExternal();
        var tree = ValueTree("677.941");

        var tickAt = new DateTime(2026, 10, 30, 15, 0, 0, 123);
        t1.RecordExternalSample(tickAt, tree);
        t2.RecordExternalSample(tickAt, tree);

        Assert.NotEmpty(t1.Records);
        Assert.NotEmpty(t2.Records);
        Assert.All(t1.Records, r => Assert.Equal(tickAt, r.Timestamp));
        Assert.All(t2.Records, r => Assert.Equal(tickAt, r.Timestamp));
        // 任务B 靠路径锁定的节点实际值是 677.941（Name 快照过期不影响）
        Assert.Equal("677.941", t2.Records[0].Value);
    }

    [Fact]
    public void RecordExternalSample_NameChanged_WithElemPath_StillRecords()
    {
        // 创建任务时 Name=0.185013（已过期）+ 结构路径 "0"：路径不看 Name → 锁定节点持续记录实际值
        var task = new MonitorTask(MakeConfig("任务A", elemName: "0.185013", elemPath: "0"));
        task.ExternallyDriven = true;
        task.StartExternal();
        task.RecordExternalSample(DateTime.Now, ValueTree("677.941"));
        Assert.NotEmpty(task.Records);
        Assert.Equal("677.941", task.Records[0].Value);
    }

    [Fact]
    public void RecordExternalSample_NameChanged_NoPath_SkipsRecord()
    {
        // 无结构路径 + Name 已变化 → 精确匹配失败，不做放宽兜底（取错节点比漏采更糟）：跳过本轮不记空点/错点
        var task = new MonitorTask(MakeConfig("任务A", elemName: "0.185013"));
        task.ExternallyDriven = true;
        task.StartExternal();
        task.RecordExternalSample(DateTime.Now, ValueTree("677.941"));
        Assert.Empty(task.Records);
    }

    [Fact]
    public void StartExternal_StateTransitions_IdleRunningStopped()
    {
        var task = new MonitorTask(MakeConfig("任务A"));
        Assert.Equal(TaskRunState.Idle, task.State);

        task.ExternallyDriven = true;
        task.StartExternal();
        Assert.Equal(TaskRunState.Running, task.State);

        task.RequestStop();
        Assert.True(task.IsStopRequested);
        task.MarkStopped();
        Assert.Equal(TaskRunState.Stopped, task.State);

        // Stopped 可重新同步启动
        task.StartExternal();
        Assert.Equal(TaskRunState.Running, task.State);
    }

    [Fact]
    public void RecordExternalSample_SampleCountStop_CompletesAfterCount()
    {
        var task = new MonitorTask(MakeConfig("任务A", stop: new SampleCountStopSpec { Count = 2 }));
        task.ExternallyDriven = true;
        task.StartExternal();
        var tree = ValueTree("677.941");

        task.RecordExternalSample(DateTime.Now, tree);
        Assert.Equal(TaskRunState.Running, task.State);
        task.RecordExternalSample(DateTime.Now.AddMilliseconds(500), tree);
        Assert.Equal(TaskRunState.Completed, task.State); // 达到次数 → 自动完成
    }

    [Fact]
    public void MarkCompleted_FromRunning_SetsCompleted()
    {
        // 协调器在组监控时长到期时统一调用 MarkCompleted：全组同时完成
        var task = new MonitorTask(MakeConfig("任务A"));
        task.ExternallyDriven = true;
        task.StartExternal();
        Assert.Equal(TaskRunState.Running, task.State);

        task.MarkCompleted();
        Assert.Equal(TaskRunState.Completed, task.State);

        // 已完成状态再调停止/完成均为 no-op（协调器兜底段不覆盖终态）
        task.MarkStopped();
        task.MarkCompleted();
        Assert.Equal(TaskRunState.Completed, task.State);
    }
}

/// <summary>AppLog 行为：每次启动新建一份日志（启动时刻命名）；文件被删/被占用时继续保存不丢日志。</summary>
[Collection("AppLogFile")]
public class AppLogTests : IDisposable
{
    // AppLog 目录/文件在进程内只解析一次（Lazy）——本类所有测试共用同一份日志文件，Dispose 统一清理
    public void Dispose()
    {
        AppLog.FlushSync(); // 后台写线程可能还有尾行在队列——先收尾再删文件
        try
        {
            File.Delete(AppLog.LogFilePath);
            var baseName = Path.GetFileNameWithoutExtension(AppLog.LogFilePath);
            for (int i = 1; i <= 9; i++)
                File.Delete(Path.Combine(AppLog.LogDir, $"{baseName}_{i}.log"));
        }
        catch { }
    }

    [Fact]
    public void LogFilePath_NamedByStartupTimestamp()
    {
        // 每次打开软件都新建一份日志：文件名 = 启动时刻 yyyyMMdd_HHmmss
        Assert.Matches(new System.Text.RegularExpressions.Regex(@"^\d{8}_\d{6}\.log$"),
            Path.GetFileName(AppLog.LogFilePath));
    }

    [Fact]
    public void Write_DeletedLogFile_RecreatesAndKeepsSaving()
    {
        // 测试过程中日志被删除 → 后续写入自动重建文件，日志继续保存
        // （AppLog 已后台化：断言文件前 FlushSync 收尾，等写线程清队列）
        AppLog.Write("TEST", "before delete");
        AppLog.FlushSync();
        Assert.True(File.Exists(AppLog.LogFilePath));

        File.Delete(AppLog.LogFilePath);
        Assert.False(File.Exists(AppLog.LogFilePath));

        AppLog.Write("TEST", "after delete");
        AppLog.FlushSync();
        Assert.True(File.Exists(AppLog.LogFilePath));
        Assert.Contains("after delete", File.ReadAllText(AppLog.LogFilePath));
    }

    [Fact]
    public void Write_FileLockedByOthers_FallsBackToAlternateFile()
    {
        // 日志被外部进程独占（或删除后句柄未释放 delete-pending）：降级备用文件继续保存
        AppLog.Write("TEST", "warmup");
        AppLog.FlushSync();
        using (new FileStream(AppLog.LogFilePath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            AppLog.Write("TEST", "while locked");
            AppLog.FlushSync(); // 写线程在锁内做 短重试→降级，本同步等待其写完备用文件
        }

        var baseName = Path.GetFileNameWithoutExtension(AppLog.LogFilePath);
        var alt = Path.Combine(AppLog.LogDir, $"{baseName}_1.log");
        Assert.True(File.Exists(alt));
        Assert.Contains("while locked", File.ReadAllText(alt));
    }
}

/// <summary>录制任务模型：树形步骤 JSON 持久化 round-trip 与列表展示文本。</summary>
/// <summary>AppLog 是全局静态单例日志：触碰它的测试类放同一禁并行集合，避免删日志文件互踩。</summary>
[CollectionDefinition("AppLogFile", DisableParallelization = true)]
public class AppLogFileCollection;

[Collection("AppLogFile")]
public class RecordingTaskTests
{    [Fact]
    public void ToFromJson_NestedTree_PreservesAllFields()
    {
        // 嵌套结构：loop 内含 delay+trigger，trigger 又带子步骤（多层嵌套的最小全类型覆盖）
        var task = new RecordingTask
        {
            Name = "冒烟任务",
            Mode = "uia",
            Steps =
            {
                new StepNode
                {
                    Kind = StepKinds.Action,
                    Action = new ActionRecord
                    {
                        Timestamp = new DateTime(2026, 11, 4, 12, 0, 0),
                        ElementPath = "spec:v1|test",
                        ElementName = "开始按钮",
                        PatternName = "InvokePattern",
                        MethodName = "Invoke",
                        Parameters = new object?[] { "参数1" },
                        Success = true,
                        Result = "OK",
                    },
                },
                new StepNode { Kind = StepKinds.Delay, DelayMs = 2500, IsEnabled = false },
                new StepNode { Kind = StepKinds.Timer, TriggerAt = new DateTime(2026, 12, 25, 8, 30, 0) },
                // 截图步骤：spec 定位 + 显示名 + 保存目录（运行时 img-时间戳.png 自动存入该目录）
                new StepNode
                {
                    Kind = StepKinds.Screenshot,
                    ScreenshotSpec = "spec:v1|autoId=btnSave",
                    ScreenshotName = "保存按钮",
                    ScreenshotDir = @"D:\uitreemonitor\shots",
                    ScreenshotFastMode = true, // 项3：快速捕获随 JSON 往返
                },
                new StepNode
                {
                    Kind = StepKinds.Loop,
                    LoopCount = 5,
                    LoopIntervalMs = 200,
                    Children =
                    {
                        new StepNode { Kind = StepKinds.Delay, DelayMs = 300 },
                        new StepNode
                        {
                            Kind = StepKinds.Trigger,
                            Trigger = new ElementTriggerSpec
                            {
                                ElementSpec = "coord:v1|100,200",
                                ElementName = "温度显示",
                                Property = "Value",
                                Condition = "Greater",
                                ExpectedValue = "100",
                                TimeoutSec = 30,
                                PollIntervalMs = 500,
                            },
                            Children = { new StepNode { Kind = StepKinds.Delay, DelayMs = 50 } },
                        },
                    },
                },
            },
        };

        var back = RecordingTask.FromJson(task.ToJson());

        Assert.NotNull(back);
        Assert.Equal(task.Id, back!.Id);                       // Guid 往返保持
        Assert.Equal("冒烟任务", back.Name);
        Assert.Equal("uia", back.Mode);
        Assert.Equal(5, back.Steps.Count);

        // action：全部字段（Parameters 往返后元素为 JsonElement，仅验证结构）
        var action = back.Steps[0];
        Assert.True(action.IsEnabled);
        Assert.NotNull(action.Action);
        Assert.Equal(new DateTime(2026, 11, 4, 12, 0, 0), action.Action!.Timestamp);
        Assert.Equal("spec:v1|test", action.Action.ElementPath);
        Assert.Equal("开始按钮", action.Action.ElementName);
        Assert.Equal("InvokePattern", action.Action.PatternName);
        Assert.Equal("Invoke", action.Action.MethodName);
        Assert.True(action.Action.Success);
        Assert.Equal("OK", action.Action.Result);
        Assert.Single(action.Action.Parameters!);

        // delay：字段 + 禁用标记
        var delay = back.Steps[1];
        Assert.Equal(StepKinds.Delay, delay.Kind);
        Assert.False(delay.IsEnabled);
        Assert.Equal(2500, delay.DelayMs);

        // timer：触发时刻
        Assert.Equal(new DateTime(2026, 12, 25, 8, 30, 0), back.Steps[2].TriggerAt);

        // screenshot：spec/显示名/保存目录/快速模式完整往返
        var shot = back.Steps[3];
        Assert.Equal(StepKinds.Screenshot, shot.Kind);
        Assert.Equal("spec:v1|autoId=btnSave", shot.ScreenshotSpec);
        Assert.Equal("保存按钮", shot.ScreenshotName);
        Assert.Equal(@"D:\uitreemonitor\shots", shot.ScreenshotDir);
        Assert.True(shot.ScreenshotFastMode); // 项3

        // loop：参数与两层嵌套
        var loop = back.Steps[4];
        Assert.Equal(StepKinds.Loop, loop.Kind);
        Assert.Equal(5, loop.LoopCount);
        Assert.Equal(200, loop.LoopIntervalMs);
        Assert.Equal(LoopEndModes.Count, loop.LoopEndMode);   // 旧格式无该字段 → 默认 count（向后兼容）
        Assert.Equal(2, loop.Children.Count);
        Assert.Equal(300, loop.Children[0].DelayMs);

        // trigger：完整触发器配置 + 子步骤
        var trig = loop.Children[1];
        Assert.Equal(StepKinds.Trigger, trig.Kind);
        Assert.NotNull(trig.Trigger);
        Assert.Equal("coord:v1|100,200", trig.Trigger!.ElementSpec);
        Assert.Equal("温度显示", trig.Trigger.ElementName);
        Assert.Equal("Value", trig.Trigger.Property);
        Assert.Equal("Greater", trig.Trigger.Condition);
        Assert.Equal("100", trig.Trigger.ExpectedValue);
        Assert.Equal(30, trig.Trigger.TimeoutSec);
        Assert.Equal(500, trig.Trigger.PollIntervalMs);
        Assert.Single(trig.Children);
        Assert.Equal(50, trig.Children[0].DelayMs);
    }

    [Fact]
    public void FromJson_Invalid_ReturnsNull()
    {
        Assert.Null(RecordingTask.FromJson("{ 不是合法 JSON"));
    }

    [Fact]
    public void DisplayText_AllKinds_Formatted()
    {
        // 循环：无间隔不显示间隔段，有间隔显示毫秒数
        Assert.Equal("🔁 循环 ×3", new StepNode { Kind = StepKinds.Loop, LoopCount = 3, LoopIntervalMs = 0 }.DisplayText);
        Assert.Contains("每轮间隔 500ms", new StepNode { Kind = StepKinds.Loop }.DisplayText);
        Assert.Equal("⏱ 延时 1200ms", new StepNode { Kind = StepKinds.Delay, DelayMs = 1200 }.DisplayText);
        Assert.Equal("⏰ 定时 2026-11-04 09:05:00",
            new StepNode { Kind = StepKinds.Timer, TriggerAt = new DateTime(2026, 11, 4, 9, 5, 0) }.DisplayText);

        // 触发器：元素名 + 属性 + 条件 + 期望值；无子步骤 Detail 标注纯等待点
        var trig = new StepNode
        {
            Kind = StepKinds.Trigger,
            Trigger = new ElementTriggerSpec { ElementName = "温度", Property = "Value", Condition = "Greater", ExpectedValue = "80" },
        };
        Assert.Equal("⚗ 触发器（元素·旧版）：温度 的 Value > 80", trig.DisplayText); // 批2.5：元素触发器标注"旧版"
        Assert.Contains("纯等待点", trig.DetailText);

        // 动作：Pattern.Method 元素名
        Assert.Equal("InvokePattern.Invoke 按钮",
            new StepNode { Kind = StepKinds.Action, Action = new ActionRecord { PatternName = "InvokePattern", MethodName = "Invoke", ElementName = "按钮" } }
            .DisplayText);

        // 截图：元素名 + 保存目录；未配置 spec 时标注未配置
        var shot = new StepNode
        {
            Kind = StepKinds.Screenshot,
            ScreenshotSpec = "spec:v1|autoId=btnSave",
            ScreenshotName = "保存按钮",
            ScreenshotDir = @"D:\uitreemonitor\shots",
        };
        Assert.Equal("📷 截图 保存按钮", shot.DisplayText);
        Assert.Equal(@"保存目录 D:\uitreemonitor\shots", shot.DetailText); // 未运行=中性配置提示（"保存于"完成时读起来像成功）
        Assert.Equal("已保存 D:\\uitreemonitor\\shots\\img-1.png",
            new StepNode { Kind = StepKinds.Screenshot, ScreenshotDir = @"D:\uitreemonitor\shots", RunResult = "已保存 D:\\uitreemonitor\\shots\\img-1.png" }.DetailText); // 跑过=真实运行结果
        Assert.Equal("📷 截图（未配置）", new StepNode { Kind = StepKinds.Screenshot }.DisplayText);
    }

    [Fact]
    public void DetailText_RunResultPreferred_OverConfigText()
    {
        // 灰字列与日志一致性契约：跑过（RunResult 非空）显示真实结果，没跑过显示中性配置提示。
        // 条件/变量/计算/读值/触发器与截图同一规则（2026-12-19 一致性审计）。
        Assert.Equal("存入变量 {who}",
            new StepNode { Kind = StepKinds.SetVar, VarName = "who" }.DetailText);
        Assert.Equal("who = lfy",
            new StepNode { Kind = StepKinds.SetVar, VarName = "who", RunResult = "who = lfy" }.DetailText);
        Assert.Equal("子步骤 2 个（不满足=整段跳过）",
            new StepNode { Kind = StepKinds.Condition, Children = { new(), new() } }.DetailText);
        Assert.Equal("baseNum 7 → 满足",
            new StepNode { Kind = StepKinds.Condition, RunResult = "baseNum 7 → 满足" }.DetailText);
        Assert.Equal("表达式：{baseNum} * 2",
            new StepNode { Kind = StepKinds.Calc, CalcExpression = "{baseNum} * 2" }.DetailText);
        Assert.Equal("doubled = 14",
            new StepNode { Kind = StepKinds.Calc, CalcExpression = "{baseNum} * 2", VarName = "doubled", RunResult = "doubled = 14" }.DetailText);
        Assert.Equal("who = (空)",
            new StepNode { Kind = StepKinds.ReadValue, VarName = "who", RunResult = "who = (空)" }.DetailText);
        var trig = new StepNode
        {
            Kind = StepKinds.Trigger,
            Trigger = new ElementTriggerSpec { ElementName = "状态栏", TimeoutSec = 10 },
        };
        Assert.Equal("超时 10s（纯等待点）", trig.DetailText);
        trig.RunResult = "已触发：Name = '完成'，执行子步骤 1 个";
        Assert.Equal("已触发：Name = '完成'，执行子步骤 1 个", trig.DetailText);
    }

    [Fact]
    public void NotifyAndPrompt_JsonRoundTrip_PreservesConfig()
    {
        // 通知 + 弹窗两类新步骤：全部配置字段 camelCase JSON 往返；RunResult 运行态不入文件
        var notify = new StepNode { Kind = StepKinds.Notification, NotifyTitle = "阶段完成", NotifyText = "已处理 10 条" };
        var prompt = new StepNode
        {
            Kind = StepKinds.Prompt,
            PromptMode = PromptModes.Number,
            PromptTitle = "输入阈值",
            PromptText = "请输入本次的上限值",
            PromptDefault = "80",
        };
        var task = new RecordingTask { Name = "通知弹窗任务", Steps = { notify, prompt } };

        var back = RecordingTask.FromJson(task.ToJson());

        Assert.NotNull(back);
        Assert.Equal(2, back!.Steps.Count);

        var backNotify = back.Steps[0];
        Assert.Equal(StepKinds.Notification, backNotify.Kind);
        Assert.Equal("阶段完成", backNotify.NotifyTitle);
        Assert.Equal("已处理 10 条", backNotify.NotifyText);

        var backPrompt = back.Steps[1];
        Assert.Equal(StepKinds.Prompt, backPrompt.Kind);
        Assert.Equal(PromptModes.Number, backPrompt.PromptMode);
        Assert.Equal("输入阈值", backPrompt.PromptTitle);
        Assert.Equal("请输入本次的上限值", backPrompt.PromptText);
        Assert.Equal("80", backPrompt.PromptDefault);
    }

    [Fact]
    public void NotifyAndPrompt_DisplayText_And_RunResult()
    {
        // 通知：默认文案标注 / 自定义正文
        Assert.Equal("🔔 通知（默认：执行进度）", new StepNode { Kind = StepKinds.Notification }.DisplayText);
        Assert.Contains("自定义正文",
            new StepNode { Kind = StepKinds.Notification, NotifyText = "一行\n自定义正文" }.DisplayText);

        // 弹窗：按模式标注
        Assert.Contains("是/否确认", new StepNode { Kind = StepKinds.Prompt, PromptMode = PromptModes.YesNo }.DisplayText);
        Assert.Contains("输入文本", new StepNode { Kind = StepKinds.Prompt, PromptMode = PromptModes.Text }.DisplayText);
        Assert.Contains("输入数值", new StepNode { Kind = StepKinds.Prompt, PromptMode = PromptModes.Number }.DisplayText);
        Assert.Contains("用户确认", new StepNode { Kind = StepKinds.Prompt }.DisplayText);

        // 运行结果记账：默认模式 PromptMode=ok → DetailText 显示最近应答
        var ran = new StepNode { Kind = StepKinds.Prompt, PromptMode = PromptModes.YesNo, RunResult = "用户选择：是" };
        Assert.Contains("用户选择：是", ran.DetailText);
        // PromptAnswer 语义：取消标记独立于 Confirmed
        Assert.True(PromptAnswer.Cancel().Cancelled);
        Assert.False(new PromptAnswer(false, null).Cancelled); // 选"否"≠取消
    }

    [Fact]
    public void TaskExpression_Eval_ArithmeticPrecedenceAndErrors()
    {
        // 四则运算优先级与括号（Invariant 小数）
        Assert.Equal(7, TaskExpression.Eval("1 + 2 * 3"));
        Assert.Equal(9, TaskExpression.Eval("(1 + 2) * 3"));
        Assert.Equal(-6, TaskExpression.Eval("-2 * 3"));
        Assert.Equal(2.5, TaskExpression.Eval("5 / 2"));
        Assert.Equal(0.1 + 0.2, TaskExpression.Eval("0.1 + 0.2"), 10);
        Assert.Equal(1, TaskExpression.Eval("10 % 3"));
        Assert.Equal(4, TaskExpression.Eval("2 * (1 + (3 - 2))"));

        // fail-closed：除以 0 / 括号不配对 / 多余字符 / 空表达式都抛错
        Assert.Throws<InvalidOperationException>(() => TaskExpression.Eval("1 / 0"));
        Assert.Throws<InvalidOperationException>(() => TaskExpression.Eval("(1 + 2"));
        Assert.Throws<InvalidOperationException>(() => TaskExpression.Eval("1 + 2 abc"));
        Assert.Throws<InvalidOperationException>(() => TaskExpression.Eval("  "));
        Assert.Throws<InvalidOperationException>(() => TaskExpression.Eval("$5"));
    }

    [Fact]
    public void TaskExpression_Substitute_ReplacesKnownVars_FailsOnUnknown()
    {
        var vars = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["limit"] = "80", ["name"] = "温度" };

        // 已定义变量替换（大小写不敏感、多次出现、与文字混排、算式先替换后可求值）
        Assert.Equal("阈值 80 上限", TaskExpression.Substitute("阈值 {limit} 上限", vars));
        Assert.Equal("80 * 2 + 1", TaskExpression.Substitute("{limit} * 2 + 1", vars));
        Assert.Equal(161, TaskExpression.SubstituteAndEval("{LIMIT} * 2 + 1", vars));
        Assert.Equal("温度=80", TaskExpression.Substitute("{name}={limit}", vars));

        // 未定义变量抛错（fail-closed，不做空串回退）；空文本原样返回
        var ex = Assert.Throws<InvalidOperationException>(() => TaskExpression.Substitute("{missing}", vars));
        Assert.Contains("{missing}", ex.Message);
        Assert.Equal("", TaskExpression.Substitute("", vars));
        // 非变量花括号内容不动
        Assert.Equal("{123}", TaskExpression.Substitute("{123}", vars));
        Assert.True(TaskExpression.IsValidVarName("_a1"));
        Assert.False(TaskExpression.IsValidVarName("1a"));
        Assert.False(TaskExpression.IsValidVarName("a-b"));
    }

    [Fact]
    public void ReadValueCalcCondition_JsonRoundTrip_PreservesConfig()
    {
        var task = new RecordingTask
        {
            Name = "传参条件任务",
            Steps =
            {
                new StepNode
                {
                    Kind = StepKinds.ReadValue,
                    ReadValueTarget = new ReadValueSpec
                    {
                        ElementSpec = "spec:v2|proc=demo|pid=1|path=0/1|sig=aa,bb|type=Text|class=T",
                        ElementName = "温度显示",
                        Property = "Value",
                    },
                    VarName = "temp",
                },
                new StepNode { Kind = StepKinds.Calc, VarName = "limit", CalcExpression = "{temp} * 2 + 1" },
                new StepNode
                {
                    Kind = StepKinds.Condition,
                    ConditionLeft = "{temp}",
                    ConditionOp = ConditionOps.Greater,
                    ConditionRight = "{limit} * 0.5",
                    Children = { new StepNode { Kind = StepKinds.Notification, NotifyText = "超阈值" } },
                },
            },
        };

        var back = RecordingTask.FromJson(task.ToJson());

        Assert.NotNull(back);
        Assert.Equal(3, back!.Steps.Count);

        var rv = back.Steps[0];
        Assert.Equal(StepKinds.ReadValue, rv.Kind);
        Assert.NotNull(rv.ReadValueTarget);
        Assert.Equal("温度显示", rv.ReadValueTarget!.ElementName);
        Assert.Equal("Value", rv.ReadValueTarget.Property);
        Assert.Contains("spec:v2|proc=demo", rv.ReadValueTarget.ElementSpec);
        Assert.Equal("temp", rv.VarName);

        var calc = back.Steps[1];
        Assert.Equal(StepKinds.Calc, calc.Kind);
        Assert.Equal("limit", calc.VarName);
        Assert.Equal("{temp} * 2 + 1", calc.CalcExpression);

        var cond = back.Steps[2];
        Assert.Equal(StepKinds.Condition, cond.Kind);
        Assert.Equal("{temp}", cond.ConditionLeft);
        Assert.Equal(ConditionOps.Greater, cond.ConditionOp);
        Assert.Equal("{limit} * 0.5", cond.ConditionRight);
        Assert.Single(cond.Children);
    }

    [Fact]
    public void SetVar_JsonRoundTrip_PreservesConfig()
    {
        var task = new RecordingTask
        {
            Name = "设置变量任务",
            Steps =
            {
                new StepNode { Kind = StepKinds.SetVar, VarName = "mode", VarValue = "待机" },
                new StepNode { Kind = StepKinds.SetVar, VarName = "threshold", VarValue = "{v} * 2 + 10" },
            },
        };

        var back = RecordingTask.FromJson(task.ToJson());

        Assert.NotNull(back);
        Assert.Equal(2, back!.Steps.Count);
        Assert.All(back.Steps, s => Assert.Equal(StepKinds.SetVar, s.Kind));
        Assert.Equal("mode", back.Steps[0].VarName);
        Assert.Equal("待机", back.Steps[0].VarValue);
        Assert.Equal("threshold", back.Steps[1].VarName);
        Assert.Equal("{v} * 2 + 10", back.Steps[1].VarValue);
    }

    [Fact]
    public void SetVar_DisplayText_Formatted()
    {
        var unconfigured = new StepNode { Kind = StepKinds.SetVar };
        Assert.Equal("📦 变量（未配置）", unconfigured.DisplayText);

        var configured = new StepNode { Kind = StepKinds.SetVar, VarName = "mode", VarValue = "待机" };
        Assert.Equal("📦 变量 {mode} = 待机", configured.DisplayText);
        Assert.Equal("存入变量 {mode}", configured.DetailText);
    }

    [Fact]
    public void ReadValueCalcCondition_DisplayText_Formatted()
    {
        // 读值：元素.属性 → {变量}；未配置标注
        var rv = new StepNode
        {
            Kind = StepKinds.ReadValue,
            ReadValueTarget = new ReadValueSpec { ElementName = "温度显示", Property = "Value" },
            VarName = "temp",
        };
        Assert.Equal("📥 读值 温度显示.Value → {temp}", rv.DisplayText);
        Assert.Equal("📥 读值（未配置）", new StepNode { Kind = StepKinds.ReadValue }.DisplayText);
        Assert.Equal("存入变量 {temp}", rv.DetailText);

        // 计算：{变量} = 表达式
        var calc = new StepNode { Kind = StepKinds.Calc, VarName = "limit", CalcExpression = "{temp} * 2" };
        Assert.Contains("limit", calc.DisplayText);
        Assert.Contains("{temp} * 2", calc.DisplayText);
        Assert.Contains("表达式：{temp} * 2", calc.DetailText);

        // 条件：左值 运算符 右值 + 子步骤数
        var cond = new StepNode
        {
            Kind = StepKinds.Condition,
            ConditionLeft = "{temp}", ConditionOp = ConditionOps.Greater, ConditionRight = "80",
            Children = { new StepNode { Kind = StepKinds.Delay, DelayMs = 100 } },
        };
        Assert.Contains("{temp}", cond.DisplayText);
        Assert.Contains(ConditionOps.Greater, cond.DisplayText);
        Assert.Contains("1 个子步骤", cond.DisplayText);
        Assert.Contains("不满足=整段跳过", cond.DetailText);
    }

    [Fact]
    public void Runner_CalcConditionFlow_DefaultVars_Accounted()
    {
        // 端到端（真实 STA 回放线程）：calc 存变量 → 条件满足 → 条件子步骤通知执行；
        // 内置默认变量 last/lastOk/index/round/total 全程自动维护
        var task = new RecordingTask
        {
            Name = "变量流测试",
            Steps =
            {
                new StepNode { Kind = StepKinds.Calc, VarName = "x", CalcExpression = "2 + 3" },
                new StepNode
                {
                    Kind = StepKinds.Condition,
                    ConditionLeft = "{x}",
                    ConditionOp = ConditionOps.GreaterOrEqual,
                    ConditionRight = "5",
                    Children = { new StepNode { Kind = StepKinds.Calc, VarName = "y", CalcExpression = "{x} * 10" } },
                },
            },
        };
        using var runner = new RecordingTaskRunner(task, _ => null);
        var done = new ManualResetEventSlim();
        runner.StateChanged += s =>
        {
            if (s.State is RecTaskRunState.Completed or RecTaskRunState.Failed or RecTaskRunState.Cancelled)
                done.Set();
        };
        runner.Start();
        Assert.True(done.Wait(TimeSpan.FromSeconds(15)), "任务未在 15s 内结束");
        Assert.Equal(RecTaskRunState.Completed, runner.Snapshot.State);

        // 用户变量：calc 求值与条件子步骤内的传参引用
        Assert.Equal("5", runner.Variables["x"]);
        Assert.Equal("50", runner.Variables["y"]);
        // lastResult/lastOk=条件子步骤（calc y=50）；total 已退场（20261228：只有循环里才有 index/total）
        Assert.False(runner.Variables.ContainsKey("total"));
        Assert.Equal("50", runner.Variables["lastResult"]);
        Assert.Equal("True", runner.Variables["lastOk"]);
        Assert.Equal("{y} = 50（数值）", task.Steps[1].Children[0].RunResult); // RunResult 记账（批3：结果类型一并标注）
    }

    [Fact]
    public void Runner_SetVar_LiteralExprAndVarRef()
    {
        // 端到端：设置变量（字面值 / 含 {变量} 引用）→ 计算引用变量 → 条件消费 → 条件子步骤再引用；
        // 验证"新增变量"步骤把值传给变量、变量再传给后续步骤的完整链路（算术求值走 calc 链式替换）
        var task = new RecordingTask
        {
            Name = "设置变量流测试",
            Steps =
            {
                new StepNode { Kind = StepKinds.SetVar, VarName = "label", VarValue = "待机" },
                new StepNode { Kind = StepKinds.SetVar, VarName = "stamp", VarValue = "2026-12-18" }, // 含 - 的文本不被误当算式
                new StepNode { Kind = StepKinds.SetVar, VarName = "idx", VarValue = "3" },
                new StepNode { Kind = StepKinds.Calc, VarName = "total", CalcExpression = "{idx} * 10" },
                new StepNode
                {
                    Kind = StepKinds.Condition,
                    ConditionLeft = "{idx}",
                    ConditionOp = ConditionOps.GreaterOrEqual,
                    ConditionRight = "2",
                    Children = { new StepNode { Kind = StepKinds.SetVar, VarName = "verdict", VarValue = "{label}-OK" } },
                },
            },
        };
        using var runner = new RecordingTaskRunner(task, _ => null);
        var done = new ManualResetEventSlim();
        runner.StateChanged += s =>
        {
            if (s.State is RecTaskRunState.Completed or RecTaskRunState.Failed or RecTaskRunState.Cancelled)
                done.Set();
        };
        runner.Start();
        Assert.True(done.Wait(TimeSpan.FromSeconds(15)), "任务未在 15s 内结束");
        Assert.Equal(RecTaskRunState.Completed, runner.Snapshot.State);

        Assert.Equal("待机", runner.Variables["label"]);       // 字面值直存
        Assert.Equal("2026-12-18", runner.Variables["stamp"]); // 含 - 的文本原样保存（不误判算式）
        Assert.Equal("30", runner.Variables["total"]);         // calc 引用变量 idx（=3）→ 30（index 内置已退场，改用声明变量）
        Assert.Equal("待机-OK", runner.Variables["verdict"]);  // 条件子步骤引用变量
        Assert.Equal("True", runner.Variables["lastOk"]);
        Assert.Equal("{verdict} = 待机-OK", task.Steps[4].Children[0].RunResult); // 项7：{变量} 形态
    }

    [Fact]
    public void TaskVariables_JsonRoundTrip_AndNotifyDurationDefault()
    {
        // 任务级变量声明随任务 JSON 往返；通知步骤默认 3 秒自动关闭（0=常驻）也随 JSON 往返
        var task = new RecordingTask
        {
            Name = "变量声明测试",
            Variables =
            {
                new TaskVariable { Name = "label", DefaultValue = "待机-2026", Note = "产品状态标签" },
                new TaskVariable { Name = "threshold", DefaultValue = "80", Note = "" },
            },
            Steps = { new StepNode { Kind = StepKinds.Notification, NotifyText = "状态：{label}" } },
        };
        Assert.Equal(3, task.Steps[0].NotifyDurationSec); // 默认 3 秒

        var back = RecordingTask.FromJson(task.ToJson());
        Assert.NotNull(back);
        Assert.Equal(2, back.Variables.Count);
        Assert.Equal("label", back.Variables[0].Name);
        Assert.Equal("待机-2026", back.Variables[0].DefaultValue);
        Assert.Equal("产品状态标签", back.Variables[0].Note);
        Assert.Equal("threshold", back.Variables[1].Name);
        Assert.Equal(3, back.Steps[0].NotifyDurationSec); // 默认时长往返保留

        // 0=常驻 也随 JSON 往返
        var stickyTask = new RecordingTask { Name = "常驻通知", Steps = { new StepNode { Kind = StepKinds.Notification, NotifyDurationSec = 0 } } };
        var stickyBack = RecordingTask.FromJson(stickyTask.ToJson());
        Assert.NotNull(stickyBack);
        Assert.Equal(0, stickyBack.Steps[0].NotifyDurationSec);
    }

    [Fact]
    public void Runner_SeedsDeclaredVariables_FailClosedOnInvalidOrDuplicate()
    {
        // 声明注入：条件直接消费声明变量（无需 setvar 步骤）——变量表是任务级初值总线
        var ok = new RecordingTask
        {
            Name = "声明注入",
            Variables = { new TaskVariable { Name = "gate", DefaultValue = "10" } },
            Steps =
            {
                new StepNode
                {
                    Kind = StepKinds.Condition,
                    ConditionLeft = "{gate}",
                    ConditionOp = ConditionOps.GreaterOrEqual,
                    ConditionRight = "10",
                    Children = { new StepNode { Kind = StepKinds.SetVar, VarName = "verdict", VarValue = "过闸" } },
                },
            },
        };
        using (var runner = new RecordingTaskRunner(ok, _ => null))
        {
            var done = new ManualResetEventSlim();
            runner.StateChanged += s => { if (s.State is RecTaskRunState.Completed or RecTaskRunState.Failed) done.Set(); };
            runner.Start();
            Assert.True(done.Wait(TimeSpan.FromSeconds(15)), "任务未在 15s 内结束");
            Assert.Equal(RecTaskRunState.Completed, runner.Snapshot.State);
            Assert.Equal("10", runner.Variables["gate"]);       // 声明初值已注入
            Assert.Equal("过闸", runner.Variables["verdict"]);  // 条件消费声明变量
        }

        // fail-closed：变量名不合法 → 任务失败且错误可读（不静默改名/跳过）
        var badName = new RecordingTask
        {
            Name = "非法变量名",
            Variables = { new TaskVariable { Name = "2bad", DefaultValue = "x" } },
            Steps = { new StepNode { Kind = StepKinds.Delay, DelayMs = 1 } },
        };
        using (var runner = new RecordingTaskRunner(badName, _ => null))
        {
            var done = new ManualResetEventSlim();
            runner.StateChanged += s => { if (s.State is RecTaskRunState.Completed or RecTaskRunState.Failed) done.Set(); };
            runner.Start();
            Assert.True(done.Wait(TimeSpan.FromSeconds(15)), "任务未在 15s 内结束");
            Assert.Equal(RecTaskRunState.Failed, runner.Snapshot.State);
            Assert.Contains("2bad", runner.Snapshot.LastError);
        }

        // fail-closed：重名声明 → 任务失败
        var dup = new RecordingTask
        {
            Name = "重名变量",
            Variables = { new TaskVariable { Name = "a", DefaultValue = "1" }, new TaskVariable { Name = "A", DefaultValue = "2" } },
            Steps = { new StepNode { Kind = StepKinds.Delay, DelayMs = 1 } },
        };
        using (var runner = new RecordingTaskRunner(dup, _ => null))
        {
            var done = new ManualResetEventSlim();
            runner.StateChanged += s => { if (s.State is RecTaskRunState.Completed or RecTaskRunState.Failed) done.Set(); };
            runner.Start();
            Assert.True(done.Wait(TimeSpan.FromSeconds(15)), "任务未在 15s 内结束");
            Assert.Equal(RecTaskRunState.Failed, runner.Snapshot.State);
            Assert.Contains("重名", runner.Snapshot.LastError);
        }
    }

    [Fact]
    public void VarTypes_Validate_ByType()
    {
        // 字符串=任意文本恒合法
        Assert.Null(VarTypes.Validate(VarTypes.Text, ""));
        Assert.Null(VarTypes.Validate(VarTypes.Text, "任意文本 2026"));
        // 数值=不变文化浮点解析（含负数/小数），非数值报"须为数值"
        Assert.Null(VarTypes.Validate(VarTypes.Number, "42"));
        Assert.Null(VarTypes.Validate(VarTypes.Number, "-1.5"));
        Assert.Null(VarTypes.Validate(VarTypes.Number, ".5"));
        Assert.NotNull(VarTypes.Validate(VarTypes.Number, "abc"));
        Assert.NotNull(VarTypes.Validate(VarTypes.Number, "12px"));
        Assert.NotNull(VarTypes.Validate(VarTypes.Number, ""));
        // 布尔=仅 True/False（任意大小写），其余报错
        Assert.Null(VarTypes.Validate(VarTypes.Bool, "True"));
        Assert.Null(VarTypes.Validate(VarTypes.Bool, "false"));
        Assert.NotNull(VarTypes.Validate(VarTypes.Bool, "1"));
        Assert.NotNull(VarTypes.Validate(VarTypes.Bool, "yes"));
        // 中文名
        Assert.Equal("数值", VarTypes.DisplayName(VarTypes.Number));
        Assert.Equal("布尔", VarTypes.DisplayName(VarTypes.Bool));
        Assert.Equal("字符串", VarTypes.DisplayName(VarTypes.Text));
    }

    [Fact]
    public void TaskVariable_Type_JsonRoundTrip_DefaultsToText()
    {
        var task = new RecordingTask
        {
            Name = "类型往返",
            Variables =
            {
                new TaskVariable { Name = "n", DefaultValue = "6", Type = VarTypes.Number },
                new TaskVariable { Name = "flag", DefaultValue = "True", Type = VarTypes.Bool },
                new TaskVariable { Name = "who", DefaultValue = "自动化" }, // 未写 Type=字符串
            },
        };
        var back = RecordingTask.FromJson(task.ToJson());
        Assert.NotNull(back);
        Assert.Equal(VarTypes.Number, back.Variables[0].Type);
        Assert.Equal(VarTypes.Bool, back.Variables[1].Type);
        Assert.Equal(VarTypes.Text, back.Variables[2].Type); // 缺省=字符串
    }

    [Fact]
    public void Runner_VariableType_EnforcedFailClosed_WithBoolCanonicalization()
    {
        // ① 种子 fail-closed：数值变量初值非数值 → 启动即失败且错误可读
        var badSeed = new RecordingTask
        {
            Name = "初值类型错误",
            Variables = { new TaskVariable { Name = "n", DefaultValue = "abc", Type = VarTypes.Number } },
            Steps = { new StepNode { Kind = StepKinds.Delay, DelayMs = 1 } },
        };
        using (var runner = new RecordingTaskRunner(badSeed, _ => null))
        {
            var done = new ManualResetEventSlim();
            runner.StateChanged += s => { if (s.State is RecTaskRunState.Completed or RecTaskRunState.Failed) done.Set(); };
            runner.Start();
            Assert.True(done.Wait(TimeSpan.FromSeconds(15)), "任务未在 15s 内结束");
            Assert.Equal(RecTaskRunState.Failed, runner.Snapshot.State);
            Assert.Contains("不符合声明类型数值", runner.Snapshot.LastError);
        }

        // ② 写入 fail-closed：数值变量被 SetVar 写文本 → 该步失败，节点灰字=失败原因；写数值则通过
        var setVarTask = new RecordingTask
        {
            Name = "写入类型校验",
            Variables = { new TaskVariable { Name = "n", DefaultValue = "6", Type = VarTypes.Number } },
            Steps =
            {
                new StepNode { Kind = StepKinds.SetVar, VarName = "n", VarValue = "不是数字" },
            },
        };
        using (var runner = new RecordingTaskRunner(setVarTask, _ => null))
        {
            var done = new ManualResetEventSlim();
            runner.StateChanged += s => { if (s.State is RecTaskRunState.Completed or RecTaskRunState.Failed) done.Set(); };
            runner.Start();
            Assert.True(done.Wait(TimeSpan.FromSeconds(15)), "任务未在 15s 内结束");
            Assert.Equal(RecTaskRunState.Failed, runner.Snapshot.State);
            Assert.Contains("声明为数值", runner.Snapshot.LastError);
            Assert.Contains("声明为数值", setVarTask.Steps[0].RunResult); // 统一记账：灰字=失败原因
            Assert.Equal("6", runner.Variables["n"]); // 坏值未落总线
        }

        // ③ 布尔规范化：写 "true" 存成 "True"（条件判断比较口径稳定）；写非法值失败
        var boolTask = new RecordingTask
        {
            Name = "布尔规范化",
            Variables = { new TaskVariable { Name = "flag", DefaultValue = "False", Type = VarTypes.Bool } },
            Steps = { new StepNode { Kind = StepKinds.SetVar, VarName = "flag", VarValue = "true" } },
        };
        using (var runner = new RecordingTaskRunner(boolTask, _ => null))
        {
            var done = new ManualResetEventSlim();
            runner.StateChanged += s => { if (s.State is RecTaskRunState.Completed or RecTaskRunState.Failed) done.Set(); };
            runner.Start();
            Assert.True(done.Wait(TimeSpan.FromSeconds(15)), "任务未在 15s 内结束");
            Assert.Equal(RecTaskRunState.Completed, runner.Snapshot.State);
            Assert.Equal("True", runner.Variables["flag"]);
        }
    }

    [Fact]
    public void Runner_Notify_PassesAutoCloseDuration()
    {
        // 通知通道契约：标题/正文/自动关闭秒数三参（0=常驻）；未配置=默认 3 秒
        int? stickySec = null, defaultSec = null;
        var task = new RecordingTask
        {
            Name = "通知时长",
            Steps =
            {
                new StepNode { Kind = StepKinds.Notification, NotifyTitle = "常驻", NotifyText = "0 秒", NotifyDurationSec = 0 },
                new StepNode { Kind = StepKinds.Notification, NotifyText = "默认时长" },
            },
        };
        var ui = new PlaybackUi { Notify = (t, x, sec, _) => { if (t == "常驻") stickySec = sec; else defaultSec = sec; } };
        using var runner = new RecordingTaskRunner(task, _ => null, ui);
        var done = new ManualResetEventSlim();
        runner.StateChanged += s => { if (s.State is RecTaskRunState.Completed or RecTaskRunState.Failed) done.Set(); };
        runner.Start();
        Assert.True(done.Wait(TimeSpan.FromSeconds(15)), "任务未在 15s 内结束");
        Assert.Equal(RecTaskRunState.Completed, runner.Snapshot.State);
        Assert.Equal(0, stickySec);   // 0=常驻透传
        Assert.Equal(3, defaultSec);  // 默认 3 秒
    }

    [Fact]
    public void Runner_Screenshot_VarSubstitution_HappensBeforeResolve_FailClosed()
    {
        // 截图目录/文件名 {变量}：替换先于元素定位——未定义变量立即失败且错误可读（不浪费时间重定位）；
        // 已定义变量替换成功后才会走到定位（定位失败=元素未找到，证明替换链路无变量错误）
        var resolverCalled = 0;
        var undefined = new RecordingTask
        {
            Name = "截图未定义变量",
            Steps =
            {
                new StepNode { Kind = StepKinds.Screenshot, ScreenshotSpec = "spec:x", ScreenshotDir = @"D:\shots", ScreenshotFile = "{nope}.png" },
            },
        };
        using (var runner = new RecordingTaskRunner(undefined, _ => { resolverCalled++; return null; }))
        {
            var done = new ManualResetEventSlim();
            runner.StateChanged += s => { if (s.State is RecTaskRunState.Completed or RecTaskRunState.Failed) done.Set(); };
            runner.Start();
            Assert.True(done.Wait(TimeSpan.FromSeconds(15)), "任务未在 15s 内结束");
            Assert.Equal(RecTaskRunState.Failed, runner.Snapshot.State);
            Assert.Contains("nope", runner.Snapshot.LastError); // fail-closed：变量错误优先
            Assert.Equal(0, resolverCalled);                    // 未做无谓的元素定位
        }

        var defined = new RecordingTask
        {
            Name = "截图变量命名",
            Variables = { new TaskVariable { Name = "label", DefaultValue = "跑批-A" } },
            Steps =
            {
                new StepNode { Kind = StepKinds.Screenshot, ScreenshotSpec = "spec:x", ScreenshotDir = @"D:\shots\{label}", ScreenshotFile = "{label}_结果" },
            },
        };
        using (var runner = new RecordingTaskRunner(defined, _ => null))
        {
            var done = new ManualResetEventSlim();
            runner.StateChanged += s => { if (s.State is RecTaskRunState.Completed or RecTaskRunState.Failed) done.Set(); };
            runner.Start();
            Assert.True(done.Wait(TimeSpan.FromSeconds(15)), "任务未在 15s 内结束");
            Assert.Equal(RecTaskRunState.Failed, runner.Snapshot.State);
            Assert.Contains("截图目标元素未找到", runner.Snapshot.LastError); // {变量} 已全部替换成功 → 卡在定位（测试无真元素）
            Assert.DoesNotContain("变量", runner.Snapshot.LastError);
        }
    }

    [Fact]
    public void Runner_ConditionNotMet_SkipsChildren_LastStillOk()
    {
        // 条件不满足：子步骤整段跳过（不是失败），lastOk=True、last=不满足
        var task = new RecordingTask
        {
            Name = "条件跳过测试",
            Steps =
            {
                new StepNode
                {
                    Kind = StepKinds.Condition,
                    ConditionLeft = "1", ConditionOp = ConditionOps.Greater, ConditionRight = "2",
                    Children = { new StepNode { Kind = StepKinds.Calc, VarName = "never", CalcExpression = "1 / 0" } },
                },
            },
        };
        using var runner = new RecordingTaskRunner(task, _ => null);
        var done = new ManualResetEventSlim();
        runner.StateChanged += s =>
        {
            if (s.State is RecTaskRunState.Completed or RecTaskRunState.Failed or RecTaskRunState.Cancelled)
                done.Set();
        };
        runner.Start();
        Assert.True(done.Wait(TimeSpan.FromSeconds(15)), "任务未在 15s 内结束");
        Assert.Equal(RecTaskRunState.Completed, runner.Snapshot.State);
        Assert.False(runner.Variables.ContainsKey("never")); // 子步骤未执行
        Assert.Equal("不满足", runner.Variables["lastResult"]);
        Assert.Equal("True", runner.Variables["lastOk"]);
    }

    [Fact]
    public void Runner_CalcFailure_SetsLastOkFalse_AndFailsTask()
    {
        // 除以 0：该步失败、任务中止、lastOk=False、lastResult=错误文本（fail-closed 记账）
        var task = new RecordingTask
        {
            Name = "计算失败测试",
            Steps = { new StepNode { Kind = StepKinds.Calc, VarName = "bad", CalcExpression = "1 / 0" } },
        };
        using var runner = new RecordingTaskRunner(task, _ => null);
        var done = new ManualResetEventSlim();
        runner.StateChanged += s =>
        {
            if (s.State is RecTaskRunState.Completed or RecTaskRunState.Failed or RecTaskRunState.Cancelled)
                done.Set();
        };
        runner.Start();
        Assert.True(done.Wait(TimeSpan.FromSeconds(15)), "任务未在 15s 内结束");
        Assert.Equal(RecTaskRunState.Failed, runner.Snapshot.State);
        Assert.Equal("False", runner.Variables["lastOk"]);
        Assert.Contains("除以 0", runner.Variables["lastResult"]);
        Assert.False(runner.Variables.ContainsKey("bad")); // 失败步骤没写出变量
    }

    [Fact]
    public void Runner_LastRenamedToLastResult_OldNameNotResolved()
    {
        // 20261228 内置变量 last→lastResult 改名：新名落账可读；旧名 {last} 不再别名兼容（fail-closed=任务失败）
        var task = new RecordingTask
        {
            Name = "旧名不兼容",
            Steps =
            {
                new StepNode { Kind = StepKinds.Calc, VarName = "a", CalcExpression = "1 + 1" }, // lastResult="2"
                new StepNode { Kind = StepKinds.Calc, VarName = "viaNew", CalcExpression = "'{lastResult}'" },
                new StepNode { Kind = StepKinds.Calc, VarName = "viaOld", CalcExpression = "'{last}'" }, // 改名前旧名
            },
        };
        using var runner = new RecordingTaskRunner(task, _ => null);
        var done = new ManualResetEventSlim();
        runner.StateChanged += s =>
        {
            if (s.State is RecTaskRunState.Completed or RecTaskRunState.Failed or RecTaskRunState.Cancelled)
                done.Set();
        };
        runner.Start();
        Assert.True(done.Wait(TimeSpan.FromSeconds(15)), "任务未在 15s 内结束");
        Assert.Equal(RecTaskRunState.Failed, runner.Snapshot.State); // {last} 未定义 → fail-closed（不静默空串）
        Assert.Equal("2", runner.Variables["viaNew"]); // 新名引用（失败前已执行完）
        Assert.False(runner.Variables.ContainsKey("viaOld")); // 旧名步没跑成
        Assert.Contains("{last} 不存在", runner.Variables["lastResult"]); // 失败记账：错误文本进 lastResult（引擎既有口径）
    }

    [Fact]
    public void LoopEndModes_RoundTrip_And_Predicates()
    {
        // round-trip：duration/deadline 两新模式字段完整往返（camelCase JSON）
        var task = new RecordingTask
        {
            Steps =
            {
                new StepNode { Kind = StepKinds.Loop, LoopEndMode = LoopEndModes.Duration, LoopDurationMs = 90_000, LoopIntervalMs = 0,
                    Children = { new StepNode { Kind = StepKinds.Delay, DelayMs = 100 } } },
                new StepNode { Kind = StepKinds.Loop, LoopEndMode = LoopEndModes.Deadline,
                    LoopDeadline = new DateTime(2026, 11, 5, 18, 0, 0), LoopIntervalMs = 0 },
            },
        };
        var back = RecordingTask.FromJson(task.ToJson());
        Assert.NotNull(back);
        Assert.Equal(LoopEndModes.Duration, back!.Steps[0].LoopEndMode);
        Assert.Equal(90_000, back.Steps[0].LoopDurationMs);
        Assert.Equal(LoopEndModes.Deadline, back.Steps[1].LoopEndMode);
        Assert.Equal(new DateTime(2026, 11, 5, 18, 0, 0), back.Steps[1].LoopDeadline);

        // 每轮判定：count=轮数未达；duration=时长未满；deadline=时刻未到/已过
        var count = new StepNode { Kind = StepKinds.Loop, LoopCount = 3, LoopIntervalMs = 0 };
        Assert.True(count.LoopHasMoreRounds(2, DateTime.Now));
        Assert.False(count.LoopHasMoreRounds(3, DateTime.Now));

        var dur = new StepNode { Kind = StepKinds.Loop, LoopEndMode = LoopEndModes.Duration, LoopDurationMs = 60_000 };
        var started = DateTime.Now;
        Assert.True(dur.LoopHasMoreRounds(0, started));                                  // 未满 60s
        Assert.False(dur.LoopHasMoreRounds(0, started.AddSeconds(-61)));                  // 启动至今已 61s

        var dl = new StepNode { Kind = StepKinds.Loop, LoopEndMode = LoopEndModes.Deadline,
            LoopDeadline = DateTime.Now.AddMinutes(5) };
        Assert.True(dl.LoopHasMoreRounds(0, DateTime.Now));
        dl.LoopDeadline = DateTime.Now.AddSeconds(-1);
        Assert.False(dl.LoopHasMoreRounds(0, DateTime.Now));                              // 已过=跳过循环体

        // 显示文本：三模式
        Assert.Equal("🔁 循环 ×3", count.DisplayText);
        Assert.Equal("🔁 循环 ≤2min", new StepNode
        { Kind = StepKinds.Loop, LoopEndMode = LoopEndModes.Duration, LoopDurationMs = 120_000, LoopIntervalMs = 0 }.DisplayText);
        Assert.Equal("🔁 循环 至 18:00:00", new StepNode
        { Kind = StepKinds.Loop, LoopEndMode = LoopEndModes.Deadline,
          LoopDeadline = new DateTime(2026, 11, 5, 18, 0, 0), LoopIntervalMs = 0 }.DisplayText);

        // 时长格式化：整除取大单位（90s 非整分钟 → 秒）
        Assert.Equal("2h", StepNode.FormatDuration(7_200_000));
        Assert.Equal("5min", StepNode.FormatDuration(300_000));
        Assert.Equal("90s", StepNode.FormatDuration(90_000));
        Assert.Equal("30s", StepNode.FormatDuration(30_000));
        Assert.Equal("1500ms", StepNode.FormatDuration(1_500));
    }

    [Fact]
    public void Clone_FullField_DeepCopy()
    {
        // 回归：保存任务曾手抄字段清单（CloneSteps）漏掉 20+ 字段——截图/通知/弹窗/计算/条件/变量保存即静默丢失。
        // 字段清单已收口在 StepNode.Clone；本测试把每个字段设成非默认值再克隆比对，新增字段漏拷会在这里爆红。
        var node = new StepNode
        {
            Kind = StepKinds.Action,
            IsEnabled = false,
            Action = new ActionRecord
            {
                Timestamp = new DateTime(2026, 12, 18, 20, 38, 46),
                ElementPath = "coord:v1|2400,500",
                ElementName = "目标元素",
                PatternName = "InvokePattern",
                MethodName = "Invoke",
                Success = true,
                Result = "OK",
            },
            LoopCount = 7, LoopIntervalMs = 111,
            LoopEndMode = LoopEndModes.Duration, LoopDurationMs = 123_000,
            LoopDeadline = new DateTime(2026, 12, 31, 23, 59, 0),
            DelayMs = 321, TriggerAt = new DateTime(2027, 1, 1, 0, 1, 2),
            Trigger = new ElementTriggerSpec
            {
                ElementSpec = "spec:v2|a", ElementName = "触发目标", Property = "Name",
                Condition = "Contains", ExpectedValue = "关键字", TimeoutSec = 9, PollIntervalMs = 77,
            },
            ScreenshotSpec = "spec:v2|b", ScreenshotName = "截图名",
            ScreenshotDir = @"D:\shots", ScreenshotFile = "{shot}", ScreenshotFastMode = true,
            NotifyTitle = "通知题", NotifyText = "通知文", NotifyDurationSec = 9,
            PromptMode = PromptModes.Text, PromptTitle = "弹窗题", PromptText = "弹窗文", PromptDefault = "默认值",
            ReadValueTarget = new ReadValueSpec { ElementSpec = "spec:v2|c", ElementName = "读值目标", Property = "Value" },
            VarName = "v", VarValue = "字面值", CalcExpression = "{v} * 2",
            ConditionLeft = "{v}", ConditionOp = ConditionOps.GreaterOrEqual, ConditionRight = "42",
            Children = { new StepNode { Kind = StepKinds.Delay, DelayMs = 66 } },
        };

        var clone = node.Clone();

        // 全字段相等
        Assert.NotSame(node, clone);
        Assert.Equal(node.Id, clone.Id);                  // 保存快照保持身份（同名步骤去重等依赖）
        Assert.Equal(StepKinds.Action, clone.Kind);
        Assert.False(clone.IsEnabled);
        Assert.Same(node.Action, clone.Action);           // ActionRecord 录制后只读，共享引用
        Assert.Equal(7, clone.LoopCount);
        Assert.Equal(111, clone.LoopIntervalMs);
        Assert.Equal(LoopEndModes.Duration, clone.LoopEndMode);
        Assert.Equal(123_000, clone.LoopDurationMs);
        Assert.Equal(new DateTime(2026, 12, 31, 23, 59, 0), clone.LoopDeadline);
        Assert.Equal(321, clone.DelayMs);
        Assert.Equal(new DateTime(2027, 1, 1, 0, 1, 2), clone.TriggerAt);
        Assert.NotNull(clone.Trigger);
        Assert.Equal("spec:v2|a", clone.Trigger!.ElementSpec);
        Assert.Equal("触发目标", clone.Trigger.ElementName);
        Assert.Equal("Name", clone.Trigger.Property);
        Assert.Equal("Contains", clone.Trigger.Condition);
        Assert.Equal("关键字", clone.Trigger.ExpectedValue);
        Assert.Equal(9, clone.Trigger.TimeoutSec);
        Assert.Equal(77, clone.Trigger.PollIntervalMs);
        Assert.Equal("spec:v2|b", clone.ScreenshotSpec);
        Assert.Equal("截图名", clone.ScreenshotName);
        Assert.Equal(@"D:\shots", clone.ScreenshotDir);
        Assert.Equal("{shot}", clone.ScreenshotFile);
        Assert.True(clone.ScreenshotFastMode); // 项3：快速捕获随 Clone（漏字段=保存即静默丢配置）
        Assert.Equal("通知题", clone.NotifyTitle);
        Assert.Equal("通知文", clone.NotifyText);
        Assert.Equal(9, clone.NotifyDurationSec);
        Assert.Equal(PromptModes.Text, clone.PromptMode);
        Assert.Equal("弹窗题", clone.PromptTitle);
        Assert.Equal("弹窗文", clone.PromptText);
        Assert.Equal("默认值", clone.PromptDefault);
        Assert.NotNull(clone.ReadValueTarget);
        Assert.Equal("spec:v2|c", clone.ReadValueTarget!.ElementSpec);
        Assert.Equal("读值目标", clone.ReadValueTarget.ElementName);
        Assert.Equal("Value", clone.ReadValueTarget.Property);
        Assert.Equal("v", clone.VarName);
        Assert.Equal("字面值", clone.VarValue);
        Assert.Equal("{v} * 2", clone.CalcExpression);
        Assert.Equal("{v}", clone.ConditionLeft);
        Assert.Equal(ConditionOps.GreaterOrEqual, clone.ConditionOp);
        Assert.Equal("42", clone.ConditionRight);
        Assert.Single(clone.Children);
        Assert.Equal(66, clone.Children[0].DelayMs);

        // 深拷贝：改克隆不污染原件（嵌套 spec / 子步骤都是独立实例）
        Assert.NotSame(node.Trigger, clone.Trigger);
        Assert.NotSame(node.ReadValueTarget, clone.ReadValueTarget);
        Assert.NotSame(node.Children[0], clone.Children[0]);
        clone.Trigger.ExpectedValue = "改动";
        clone.ReadValueTarget.Property = "改动";
        clone.Children[0].DelayMs = 999;
        Assert.Equal("关键字", node.Trigger!.ExpectedValue);
        Assert.Equal("Value", node.ReadValueTarget!.Property);
        Assert.Equal(66, node.Children[0].DelayMs);
    }
}

/// <summary>spec v3 双路线契约（spec-v3-双路线契约方案.md 阶段①）：
/// route 字段解析、StepNode.Route JSON 往返、"录制产物字符串 → 解析 → 路线"契约 fixture。
/// ★ 三处契约点回归面的缓解单测：spec 格式任何一处改动破坏此 fixture 立即红灯。</summary>
public class SpecV3RouteTests
{
    [Fact]
    public void SpecV3_Parse_RouteField_StructureKeepsV2Semantics()
    {
        // structure 路线 = v2 全部字段 + route 声明（字段语义必须原样保留——录制端写、解析端读同构）
        var spec = "spec:v3|route=structure|proc=notepad|pid=123|title=%E6%97%A0%E6%A0%87%E9%A2%98" +
                   "|path=0/2/1|sig=a.b.c,d.e.f,g.h.i|autoId=okBtn|name=%E7%A1%AE%E5%AE%9A|type=Button" +
                   "|class=Button|rect=10,20,110,70|rid=42.5.1";
        var f = SpecV2.Parse(spec);
        Assert.Equal("v3", f.Version);
        Assert.Equal(Routes.Structure, f.Route);
        Assert.True(f.HasPathSig);
        Assert.Equal("42.5.1", f.RuntimeId);
        Assert.Equal("notepad", f.Proc);
        Assert.Equal(123u, f.Pid);
        Assert.Equal("无标题", f.Title);
        Assert.Equal("okBtn", f.AutomationId);
        Assert.Equal("确定", f.Name);
        Assert.Equal("Button", f.ControlType);
        Assert.True(f.HasRect);
        Assert.Equal(10, f.RectLeft);
    }

    [Fact]
    public void SpecV3_Parse_RouteField_PixelsWindowAnchor()
    {
        // pixels 路线身份（2026-12-22 二次拍板：sig[0] 认窗，标题只留展示）+ 录制时 rect + 窗口相对动作点
        var title = Uri.EscapeDataString("WDM 扩束镜光斑检测");
        var f = SpecV2.Parse($"spec:v3|route=pixels|title={title}|sig=ab.cde.fgh|winrect=1920,0,800,600|at=123,45");
        Assert.Equal("v3", f.Version);
        Assert.Equal(Routes.Pixels, f.Route);
        Assert.Equal("WDM 扩束镜光斑检测", f.Title);
        Assert.NotNull(f.Sig);
        Assert.Equal(new[] { "ab.cde.fgh" }, f.Sig);
        Assert.True(f.HasWinRect);
        Assert.Equal(1920, f.WinLeft);
        Assert.Equal(0, f.WinTop);
        Assert.Equal(800, f.WinWidth);
        Assert.Equal(600, f.WinHeight);
        Assert.True(f.HasAt);
        Assert.Equal(123, f.AtX);
        Assert.Equal(45, f.AtY);
    }

    [Fact]
    public void SpecV3_Parse_MissingRoute_YieldsEmptyRoute()
    {
        // v3 串缺 route（录制端 bug）→ Route 为空串：回放端据此显式拒绝，解析端不猜默认值
        var f = SpecV2.Parse("spec:v3|title=x");
        Assert.Equal("v3", f.Version);
        Assert.Equal("", f.Route);
    }

    [Fact]
    public void SpecV2_OldSpec_StillParsesButHasNoRoute()
    {
        // 旧格式解析层仍可解（版本标记 v2）——回放端按"格式过期"显式拒绝（不做静默兼容）
        var f = SpecV2.Parse("spec:v2|proc=a|path=0/1|sig=x.y");
        Assert.Equal("v2", f.Version);
        Assert.Equal("", f.Route);
    }

    [Fact]
    public void StepNode_Route_JsonRoundTrip_DefaultsToStructure()
    {
        var node = new StepNode { Kind = StepKinds.Action };
        Assert.Equal(Routes.Structure, node.Route);

        node.Route = Routes.Pixels;
        var json = System.Text.Json.JsonSerializer.Serialize(node,
            new System.Text.Json.JsonSerializerOptions { PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase });
        Assert.Contains("\"route\":\"pixels\"", json);

        var back = System.Text.Json.JsonSerializer.Deserialize<StepNode>(json,
            new System.Text.Json.JsonSerializerOptions { PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase });
        Assert.NotNull(back);
        Assert.Equal(Routes.Pixels, back!.Route);
    }

    [Fact]
    public void StepNode_Clone_CarriesRoute()
    {
        var node = new StepNode { Kind = StepKinds.Action, Route = Routes.Pixels };
        var clone = node.Clone();
        Assert.Equal(Routes.Pixels, clone.Route);
    }

    [Fact]
    public void StepRoutes_FromSpec_MapsPrefixToRoute()
    {
        Assert.Equal(Routes.Structure, StepRoutes.FromSpec("spec:v3|route=structure|path=0"));
        Assert.Equal(Routes.Pixels, StepRoutes.FromSpec("spec:v3|route=pixels|title=x"));
        Assert.Equal(Routes.Structure, StepRoutes.FromSpec("spec:v2|proc=a")); // 旧格式按 structure 记账（回放端拒绝）
        Assert.Equal(Routes.Structure, StepRoutes.FromSpec(null));
        Assert.Equal(Routes.Structure, StepRoutes.FromSpec("coord:v1|10,20"));
    }

    [Fact]
    public void StepRoutes_DisplayName_ForGrayColumn()
    {
        Assert.Equal("structure", Routes.DisplayName(Routes.Structure));
        Assert.Equal("pixels", Routes.DisplayName(Routes.Pixels));
        Assert.Equal("structure", Routes.DisplayName("未知值"));
    }
}

/// <summary>pixels 路线纯逻辑（spec-v3-双路线契约方案 §3.3 阶段③）：
/// spec 校验、尺寸偏差容差、候选窗判定。Win32/屏幕边界不在单测范围（真机回放验证）。</summary>
public class PixelRouteChecksTests
{
    private static readonly string PixelsSpec =
        $"spec:v3|route=pixels|title={Uri.EscapeDataString("WDM 扩束镜")}|sig=ab.cde.fgh|winrect=1920,0,800,600|at=123,45";

    [Fact]
    public void ValidateSpec_AcceptsWellFormedPixelsSpec()
    {
        var f = SpecV2.Parse(PixelsSpec);
        Assert.Null(PixelRouteChecks.ValidateSpec(f));
        Assert.Equal(1920 + 123, PixelRouteChecks.PhysicalX(f, 1920)); // 相对动作点换算：当前窗口左缘 + 相对偏移
        Assert.Equal(45, PixelRouteChecks.PhysicalY(f, 0));
    }

    [Fact]
    public void ValidateSpec_RejectsLegacyOrIncomplete()
    {
        Assert.NotNull(PixelRouteChecks.ValidateSpec(SpecV2.Parse("spec:v2|proc=a")));                 // 旧格式
        Assert.NotNull(PixelRouteChecks.ValidateSpec(SpecV2.Parse("spec:v3|route=pixels|title=x")));   // 缺 sig/winrect/at
        Assert.NotNull(PixelRouteChecks.ValidateSpec(SpecV2.Parse("spec:v3|route=pixels|title=x|winrect=0,0,800,600|at=1,2"))); // 缺 sig（2026-12-22 前的旧 pixels spec）
        Assert.NotNull(PixelRouteChecks.ValidateSpec(SpecV2.Parse("spec:v3|route=structure|path=0"))); // 路线错置
        Assert.NotNull(PixelRouteChecks.ValidateSpec(SpecV2.Parse("")));                               // 非 spec
    }

    [Fact]
    public void CheckWindowSize_WithinTolerance_Passes()
    {
        var (ok, _) = PixelRouteChecks.CheckWindowSize(800, 600, 800, 600);
        Assert.True(ok);
        (ok, _) = PixelRouteChecks.CheckWindowSize(800, 600, 836, 628); // 4.5% / ~4.7% 偏差（窗口微调合法）
        Assert.True(ok);
        (ok, _) = PixelRouteChecks.CheckWindowSize(800, 600, 840, 630); // 恰在 ±5% 边界（不超阈即放行）
        Assert.True(ok);
    }

    [Fact]
    public void CheckWindowSize_OverTolerance_FailsWithComparison()
    {
        var (ok, msg) = PixelRouteChecks.CheckWindowSize(800, 600, 1200, 600); // DPI/分辨率变化
        Assert.False(ok);
        Assert.Contains("800x600", msg);
        Assert.Contains("1200x600", msg);
        (ok, _) = PixelRouteChecks.CheckWindowSize(800, 600, 800, 400); // 高度单独超阈
        Assert.False(ok);
    }

    [Fact]
    public void CheckCandidates_NotFound_Ambiguous_Single()
    {
        var sig0 = "ab.cde.fgh";
        var (notFound, m1) = PixelRouteChecks.CheckCandidates(0, sig0);
        Assert.Equal("window_not_found", notFound);
        Assert.Contains(sig0, m1);

        // 拍板：多候选=停止运行+日志提醒，不按 rect 相似度猜
        var (ambiguous, m2) = PixelRouteChecks.CheckCandidates(2, sig0);
        Assert.Equal("window_ambiguous", ambiguous);
        Assert.Contains("2", m2);

        var (ok, _) = PixelRouteChecks.CheckCandidates(1, sig0);
        Assert.Null(ok);
    }
}

/// <summary>pixels 触发器纯逻辑（spec-v3-双路线契约方案 §3.5 阶段④）：
/// 帧差基线比较（BGRA 逐像素、通道容差、光标噪音地板）、去抖状态机、邻域矩形换算。
/// 采集（PrintWindow）与轮询循环是屏幕/COM 边界，不在单测范围（真机验证）。</summary>
public class PixelTriggerTests
{
    private static byte[] Frame(params byte[] bgra) => bgra;

    [Fact]
    public void ChangedRatio_IdenticalFrames_IsZero()
    {
        var f = Frame(10, 20, 30, 255, 40, 50, 60, 255);
        var (ok, ratio, _) = PixelTriggerChecks.ChangedRatio(f, f);
        Assert.True(ok);
        Assert.Equal(0.0, ratio);
    }

    [Fact]
    public void ChangedRatio_AllPixelsChanged_IsOne()
    {
        // 60 像素全变（> 48 噪音地板，不会被地板抹零）
        var a = new byte[4 * 60];
        var b = new byte[4 * 60];
        for (var i = 0; i < 60; i++)
        {
            a[4 * i] = 0; a[4 * i + 1] = 0; a[4 * i + 2] = 0; a[4 * i + 3] = 255;
            b[4 * i] = 255; b[4 * i + 1] = 255; b[4 * i + 2] = 255; b[4 * i + 3] = 255;
        }
        var (ok, ratio, _) = PixelTriggerChecks.ChangedRatio(a, b);
        Assert.True(ok);
        Assert.Equal(1.0, ratio);
    }

    [Fact]
    public void ChangedRatio_NoiseWithinChannelTolerance_NotCounted()
    {
        // 通道容差（默认 8）：压缩噪点/轻微抖动不算变化——半帧小噪声 → 占比 0
        var a = new byte[4 * 200];
        var b = new byte[4 * 200];
        for (var i = 0; i < 200; i++)
        {
            a[4 * i] = 100; a[4 * i + 1] = 100; a[4 * i + 2] = 100; a[4 * i + 3] = 255;
            b[4 * i] = 105; b[4 * i + 1] = 104; b[4 * i + 2] = 106; b[4 * i + 3] = 255; // 每通道 ≤5
        }
        var (ok, ratio, _) = PixelTriggerChecks.ChangedRatio(a, b);
        Assert.True(ok);
        Assert.Equal(0.0, ratio);
    }

    [Fact]
    public void ChangedRatio_BelowNoiseFloor_CountsAsUnchanged()
    {
        // 光标噪音地板（拍板风险#6 三件兜之一）：变化像素 < 地板（默认 48）= 光标划过级噪声 → 按 0 记
        var a = new byte[4 * 100];
        var b = new byte[4 * 100];
        Array.Copy(a, b, a.Length);
        for (var i = 0; i < 10; i++) b[4 * i + 1] = 250; // 仅 10 个像素变化（< 48 地板）
        var (ok, ratio, reason) = PixelTriggerChecks.ChangedRatio(a, b);
        Assert.True(ok);
        Assert.Equal(0.0, ratio);
        Assert.Contains("噪音地板", reason);
    }

    [Fact]
    public void ChangedRatio_UnreadableFrames_NotOk()
    {
        // 不可判（基线缺失/长度不一致）：Ok=false——调用方按拍板只降 warning 记账，不判 fail
        var (ok1, _, reason1) = PixelTriggerChecks.ChangedRatio(null, Frame(1, 2, 3, 255));
        Assert.False(ok1);
        Assert.NotNull(reason1);
        var (ok2, _, _) = PixelTriggerChecks.ChangedRatio(Frame(1, 2, 3, 255), Frame(1, 2, 3, 255, 4, 5, 6, 255));
        Assert.False(ok2);
    }

    [Fact]
    public void NeighborhoodRect_CenteredAndClippedToWindow()
    {
        // 窗内正常点：at±32 邻域（64x64）
        var (x, y, w, h) = PixelTriggerChecks.NeighborhoodRect(800, 600, 400, 300);
        Assert.Equal(400 - 32, x);
        Assert.Equal(300 - 32, y);
        Assert.Equal(64, w);
        Assert.Equal(64, h);

        // 靠边点：邻域裁到窗内，不出窗、面积 ≥1
        (x, y, w, h) = PixelTriggerChecks.NeighborhoodRect(800, 600, 2, 599);
        Assert.Equal(0, x);
        Assert.Equal(600, y + h); // 底边贴齐窗底（ exclusive 上界）
        Assert.True(w > 0 && h > 0);

        // 邻域比窗口还小（微型窗）：整个窗口
        (x, y, w, h) = PixelTriggerChecks.NeighborhoodRect(20, 10, 10, 5);
        Assert.Equal(0, x);
        Assert.Equal(0, y);
        Assert.Equal(20, w);
        Assert.Equal(10, h);
    }

    [Fact]
    public void DebounceCounter_FiresOnlyAfterConsecutiveOverThreshold()
    {
        // 默认去抖=连续 2 次超阈才触发（拍板 §3.5）
        var d = new PixelTriggerChecks.DebounceCounter(required: 2);
        Assert.False(d.Feed(true));  // 第 1 次超阈：还不够
        Assert.False(d.Feed(false)); // 掉回阈下：计数清零
        Assert.False(d.Feed(true));
        Assert.True(d.Feed(true));   // 连续第 2 次：触发

        // 触发后计数清零（同一基线上再次连续超阈需重新去抖）
        Assert.False(d.Feed(true));
        Assert.True(d.Feed(true));
    }

    [Fact]
    public void DebounceCounter_RequiredOne_FiresImmediately()
    {
        var d = new PixelTriggerChecks.DebounceCounter(required: 1);
        Assert.True(d.Feed(true));
        Assert.False(d.Feed(false));
        Assert.True(d.Feed(true));
    }

    [Fact]
    public void ElementTriggerSpec_PixelsFields_CloneAndIsPixels()
    {
        // pixels 帧差通道配置（Clone 漏字段=保存即静默丢配置——模型纪律）
        var t = new ElementTriggerSpec
        {
            ElementSpec = "spec:v3|route=pixels|title=abc|winrect=0,0,800,600|at=100,50",
            PixelsThresholdPct = 2.5,
            PixelsDebounce = 3,
        };
        Assert.True(t.IsPixels);
        var c = t.Clone();
        Assert.Equal(2.5, c.PixelsThresholdPct);
        Assert.Equal(3, c.PixelsDebounce);
        Assert.True(c.IsPixels);

        // 元素属性通道：structure spec → IsPixels=false，pixels 参数不参与判定
        var el = new ElementTriggerSpec { ElementSpec = "spec:v3|route=structure|path=0" };
        Assert.False(el.IsPixels);
    }
}
